using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using static VNotch.Services.Orchestra.OrchestraParsing;

namespace VNotch.Services.Orchestra;

internal sealed partial class OrchestraData
{
    private readonly object _historyGate = new();
    private readonly Dictionary<string, Transcript> _transcripts = new(StringComparer.OrdinalIgnoreCase);

    public Task<OrchestraSession?> FindSessionAsync(OrchestraRun run, CancellationToken ct = default) =>
        Task.Run(() => FindSession(run, ct), ct);

    public Task<IReadOnlyList<OrchestraHistoryEntry>> ReadHistoryAsync(OrchestraRun run, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<OrchestraHistoryEntry>>(() => ReadHistory(run, ct), ct);

    public Task<string?> ReadReportAsync(string id, CancellationToken ct = default) =>
        Task.Run(() => ReadReport(id, ct), ct);

    private OrchestraSession? FindSession(OrchestraRun run, CancellationToken ct)
    {
        if (run.Provider != "codex" || GetCodexHome(run.Account) is not { } home) return null;
        if (run.StartedAt.Year is 1 or 9999) return null;
        var days = new[] { run.StartedAt.Date, run.StartedAt.LocalDateTime.Date,
            run.StartedAt.AddMinutes(2).Date, run.StartedAt.AddMinutes(2).LocalDateTime.Date,
            run.StartedAt.AddSeconds(-5).Date, run.StartedAt.AddSeconds(-5).LocalDateTime.Date };
        var candidates = new List<OrchestraSession>();
        foreach (var date in days.Distinct())
        {
            string directory = Path.Combine(home, "sessions", date.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture));
            foreach (string file in Files(directory, "rollout-*.jsonl"))
            {
                ct.ThrowIfCancellationRequested();
                if (ReadSessionHeader(file) is { } candidate) candidates.Add(candidate);
            }
        }
        return MatchSession(run, candidates);
    }

    internal static OrchestraSession? MatchSession(OrchestraRun run, IEnumerable<OrchestraSession> sessions)
    {
        if (run.SessionId != null)
            return sessions.FirstOrDefault(session => string.Equals(session.Id, run.SessionId, StringComparison.OrdinalIgnoreCase));

        string? cwd = FullPath(run.WorkingDirectory);
        var candidates = sessions.Where(session =>
            (session.StartedAt - run.StartedAt).TotalSeconds is >= -5 and <= 120 &&
            (run.EndedAt == null || session.StartedAt <= run.EndedAt) &&
            session.Originator is null or "codex_exec" &&
            MatchesDirectory(run, cwd, session))
            .OrderBy(session => Math.Abs((session.StartedAt - run.StartedAt).TotalSeconds)).Take(2).ToArray();
        if (candidates.Length == 0) return null;
        if (candidates.Length == 2 &&
            (cwd == null || Math.Abs((candidates[1].StartedAt - run.StartedAt).TotalSeconds) -
                Math.Abs((candidates[0].StartedAt - run.StartedAt).TotalSeconds) < 1))
            return null;
        return candidates[0];
    }

    private static bool MatchesDirectory(OrchestraRun run, string? cwd, OrchestraSession session)
    {
        string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(session.WorkingDirectory));
        if (run.IsReview && leaf.StartsWith("orchestra-worker-", StringComparison.OrdinalIgnoreCase)) return true;
        return cwd != null ? PathsEqual(cwd, session.WorkingDirectory)
            : string.Equals(run.Project, MaskEmails(leaf), StringComparison.OrdinalIgnoreCase);
    }

    private static OrchestraSession? ReadSessionHeader(string file)
    {
        try
        {
            using var stream = OrchestraJsonLines.Open(file);
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() is not { Length: > 0 } line) return null;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var payload = Property(root, "payload");
            if (Text(root, "type") != "session_meta" || Identifier(payload, "id") is not { } id ||
                FullPath(Text(payload, "cwd")) is not { } cwd ||
                (Date(payload, "timestamp") ?? Date(root, "timestamp")) is not { } started) return null;
            return new(id, cwd, file, started, Text(payload, "originator"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private IReadOnlyList<OrchestraHistoryEntry> ReadHistory(OrchestraRun run, CancellationToken ct)
    {
        var result = new List<OrchestraHistoryEntry>();
        if (FindSession(run, ct) is { } session) result.AddRange(ReadTranscript(session.Path, ct));
        if (run.Provider == "chat")
        {
            if (run.Rounds > 0) result.Add(new("Round", $"{run.Rounds} chat rounds", run.EndedAt));
            if (run.Queued > 0) result.Add(new("Round", $"{run.Queued} queued messages delivered", run.EndedAt));
            if (run.Reviews > 0 || run.FindingCount > 0)
                result.Add(new("Review", $"{run.Reviews} reviews · {run.FindingCount} findings", run.EndedAt));
            foreach (string finding in run.Findings) result.Add(new("Review", finding, run.EndedAt));
            if (ReadReport(run.ReportId ?? run.Id, ct) is { } report) result.Add(new("Chat report", report, run.EndedAt));
        }
        if (!result.Any(entry => entry.Kind is "Response" or "Chat report") && run.Summary is { Length: > 0 } summary)
            result.Add(new("Summary", summary, run.EndedAt));
        if (run.Exit is { } code && code != 0)
        {
            string error = code switch
            {
                124 => "Worker timed out.",
                3221226505 or -1073740791 => "Worker crashed (0xC0000409).",
                130 => "Worker stopped.",
                _ => $"Worker exited with code {code}."
            };
            result.Add(new("Error", error, run.EndedAt));
        }
        return result;
    }

    private IReadOnlyList<OrchestraHistoryEntry> ReadTranscript(string path, CancellationToken ct)
    {
        lock (_historyGate)
        {
            if (!_transcripts.Remove(path, out var transcript)) transcript = new Transcript();
            if (_transcripts.Count >= 8) _transcripts.Remove(_transcripts.Keys.First());
            _transcripts.Add(path, transcript);
            transcript.Reader.Read(path, transcript.Clear, (entry, _) => transcript.Add(entry), ct);
            return transcript.History();
        }
    }

    private sealed class Transcript
    {
        private const int MaxEntries = 600;
        internal OrchestraJsonLines Reader { get; } = new();
        private readonly Queue<OrchestraHistoryEntry> _entries = new();
        private OrchestraHistoryEntry? _prompt;
        private int _round;
        private int _omitted;

        internal void Clear()
        {
            _entries.Clear();
            _prompt = null;
            _round = _omitted = 0;
        }

        internal void Add(JsonElement root)
        {
            var payload = Property(root, "payload");
            string? type = Text(payload, "type");
            string? kind = null, text = null;
            if (Text(root, "type") == "event_msg")
            {
                if (type == "task_started") (kind, text) = ("Round", $"Round {++_round}");
                if (type == "error") (kind, text) = ("Error", Text(payload, "message") ?? Text(payload, "error"));
            }
            else if (type == "message")
            {
                kind = Text(payload, "role") switch { "user" => "Prompt", "assistant" => "Response", _ => null };
                text = Text(payload, "content") ?? string.Join("\n", Elements(payload, "content").Select(part => Text(part, "text"))
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
                if (kind == "Prompt" && text.TrimStart().StartsWith("<environment_context>", StringComparison.Ordinal)) return;
            }
            else if (type is "function_call" or "custom_tool_call" or "web_search_call")
            {
                kind = "Tool call";
                text = string.Join("\n", new[] { Text(payload, "name"), Text(payload, "arguments") ?? Text(payload, "input") }
                    .OfType<string>());
                if (text.Length == 0 && type == "web_search_call") text = "Web search";
            }
            else if (type is "function_call_output" or "custom_tool_call_output")
            {
                kind = "Tool output";
                text = Text(payload, "output") ?? string.Join("\n", Elements(payload, "output").Select(part => Text(part, "text"))
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
            }
            if (kind == null || string.IsNullOrWhiteSpace(text)) return;
            text = MaskEmails(text);
            if (text.Length > 12000) text = text[..12000] + "\n…";
            var entry = new OrchestraHistoryEntry(kind, text, Date(root, "timestamp"));
            if (kind == "Prompt" && _prompt == null) _prompt = entry;
            _entries.Enqueue(entry);
            if (_entries.Count <= MaxEntries) return;
            _entries.Dequeue();
            _omitted++;
        }

        internal OrchestraHistoryEntry[] History()
        {
            if (_omitted == 0) return _entries.ToArray();
            var result = new List<OrchestraHistoryEntry>();
            if (_prompt != null && !_entries.Contains(_prompt)) result.Add(_prompt);
            result.Add(new("History", $"{_omitted} earlier entries omitted.", null));
            result.AddRange(_entries);
            return result.ToArray();
        }
    }

    private IReadOnlyList<OrchestraReport> ReadReports()
    {
        var reports = new List<OrchestraReport>();
        foreach (string path in Files(Path.Combine(DirectoryPath, "chat-out"), "*.md"))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (!SafeId(id)) continue;
            if (LastWrite(path) is { } modified) reports.Add(new(id, modified));
        }
        return reports.OrderByDescending(report => report.ModifiedAt).ToArray();
    }

    private string? ReadReport(string id, CancellationToken ct)
    {
        if (!SafeId(id)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var stream = OrchestraJsonLines.Open(Path.Combine(DirectoryPath, "chat-out", id + ".md"));
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[256 * 1024];
            int count = reader.ReadBlock(buffer, 0, buffer.Length);
            string text = MaskEmails(new string(buffer, 0, count));
            return text.Length == 0 ? null : reader.EndOfStream ? text : text + "\n…";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
