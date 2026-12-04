using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using VNotch.Services.ClaudeCode;
using static VNotch.Services.Orchestra.OrchestraParsing;

namespace VNotch.Services.Orchestra;

/// <summary>Read-only snapshots of Orchestra state, refreshed off the UI thread after file and process events.</summary>
internal sealed partial class OrchestraData : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan MaxDebounce = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly string DefaultCodexHome = FullPath(Environment.GetEnvironmentVariable("ORCHESTRA_CODEX_HOME")) ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    private readonly object _refreshGate = new();
    private readonly object _scheduleGate = new();
    private readonly Timer _debounce;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Process> _observedProcesses = [];
    private readonly OrchestraJsonLines _log = new();
    private readonly List<OrchestraRun> _logRuns = [];
    private readonly Dictionary<string, (OrchestraJsonLines Reader, List<OrchestraQueueItem> Items)> _queues = [];
    private long? _pendingSince;
    private OrchestraSnapshot _snapshot = OrchestraSnapshot.Empty;
    private volatile bool _disposed;

    public string DirectoryPath { get; }
    public OrchestraSnapshot Snapshot => Volatile.Read(ref _snapshot);
    public event Action? Changed;

    public OrchestraData(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? CodexAccounts.DirectoryPath);
        _debounce = new Timer(_ =>
        {
            lock (_scheduleGate) _pendingSince = null;
            try { Refresh(); }
            catch (OperationCanceledException) when (_disposed) { }
        });
        Schedule();
    }

    public OrchestraRun? GetLiveWorker(string id)
    {
        if (!SafeId(id)) return null;
        var worker = ReadJson(Path.Combine(DirectoryPath, "workers", id + ".json"), root => ParseWorker(root));
        return worker?.Id == id && IsLive(worker, LastBoot(), ProcessStart) ? worker : null;
    }

    public string? GetCodexHome(string? account)
    {
        var slots = Snapshot.Slots;
        if (account == null || string.Equals(account, "Codex", StringComparison.OrdinalIgnoreCase))
            return slots.FirstOrDefault(slot => slot.Name.Equals("Codex", StringComparison.OrdinalIgnoreCase))?.Home
                ?? DefaultCodexHome;
        return slots.FirstOrDefault(slot => slot.Name.Equals(account, StringComparison.OrdinalIgnoreCase))?.Home;
    }

    private void Refresh()
    {
        lock (_refreshGate)
        {
            if (_disposed) return;
            Watch(DirectoryPath, IsOrchestraState);

            var now = DateTimeOffset.UtcNow;
            var boot = LastBoot();
            var live = Files(Path.Combine(DirectoryPath, "workers"), "*.json")
                .Select(file => ReadJson(file, root => ParseWorker(root)))
                .OfType<OrchestraRun>().Where(run => IsLive(run, boot, ProcessStart))
                .OrderByDescending(run => run.StartedAt).ToArray();
            var recent = Files(Path.Combine(DirectoryPath, "workers", "done"), "*.json")
                .Select(file => ReadJson(file, root => ParseWorker(root, finished: true)))
                .OfType<OrchestraRun>().ToLookup(CompletionKey);

            var cutoff = now - Retention;
            _log.Read(Path.Combine(DirectoryPath, "log.jsonl"), _logRuns.Clear, (entry, offset) =>
            {
                if (ParseLog(entry, $"log-{offset}") is { } run && run.EndedAt >= cutoff) _logRuns.Add(run);
            }, _stop.Token);
            _logRuns.RemoveAll(run => run.EndedAt < cutoff);
            var byCompletion = _logRuns.Where(run => !run.IsQueueAttempt).ToLookup(CompletionKey);
            var completed = _logRuns.Where(run => !run.IsQueueAttempt)
                .OrderByDescending(run => run.EndedAt)
                .Select(run => Enrich(run, recent[CompletionKey(run)], byCompletion[CompletionKey(run)])).ToArray();
            var attempts = _logRuns.Where(run => run.IsQueueAttempt).OrderByDescending(run => run.EndedAt).ToArray();

            var slots = ReadJson(Path.Combine(DirectoryPath, CodexAccounts.SlotsFile), ParseSlots) ?? [];
            var defaultSlot = slots.FirstOrDefault(slot => PathsEqual(slot.Home, DefaultCodexHome))?.Name;
            var budget = ReadJson(Path.Combine(DirectoryPath, CodexAccounts.BudgetFile),
                root => ParseBudget(root, slots.Count == 1 ? slots[0].Name : defaultSlot)) ?? OrchestraBudget.Empty;
            var instances = ReadCosInstances(now);
            var wantedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DirectoryPath };
            foreach (string home in slots.Select(slot => slot.Home).Append(DefaultCodexHome).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var sessions = Path.Combine(home, "sessions");
                wantedPaths.Add(sessions);
                Watch(sessions, path => Path.GetFileName(path).StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
                    path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase));
            }
            foreach (var instance in instances)
            {
                if (instance.Directory is not { } directory) continue;
                string endpointDirectory = Path.Combine(directory, "control-api");
                wantedPaths.Add(endpointDirectory);
                Watch(endpointDirectory, path => Path.GetFileName(path).Equals("endpoint.json", StringComparison.OrdinalIgnoreCase));
            }
            foreach (string key in _watchers.Keys.Where(key => !wantedPaths.Contains(key)).ToArray())
            {
                _watchers[key].Dispose();
                _watchers.Remove(key);
            }

            _stop.Token.ThrowIfCancellationRequested();
            ObserveProcesses(live.Select(run => run.Pid).Concat(instances.Select(instance => instance.ProcessId))
                .OfType<int>().ToHashSet());

            // Legacy Codex records omit account when they used the primary home.
            if (defaultSlot != null)
            {
                live = live.Select(run => WithDefaultSlot(run, defaultSlot)).ToArray();
                completed = completed.Select(run => WithDefaultSlot(run, defaultSlot)).ToArray();
            }
            var next = new OrchestraSnapshot(live, completed, attempts, ReadQueue(live), slots, instances, budget)
            {
                Reports = ReadReports()
            };
            Volatile.Write(ref _snapshot, next);
        }
        if (!_disposed) Changed?.Invoke();
    }

    private static OrchestraRun WithDefaultSlot(OrchestraRun run, string slot) =>
        run.Provider == "codex" && run.Account == null ? run with { Account = slot } : run;

    private static (string Provider, string Title, string Project, long? Exit) CompletionKey(OrchestraRun run) =>
        (run.Provider, run.Title, run.Project, run.Exit);

    private static bool SameCompletion(OrchestraRun run, OrchestraRun record) => run.Id == record.Id ||
        Math.Abs((record.EndedAt!.Value - run.EndedAt!.Value).TotalSeconds) <= 3;

    private static OrchestraRun Enrich(OrchestraRun run, IEnumerable<OrchestraRun> recent, IEnumerable<OrchestraRun> log)
    {
        var matches = recent.Where(candidate => SameCompletion(run, candidate)).Take(2).ToArray();
        if (matches.Length != 1) return run;
        var metadata = matches[0];
        if (log.Where(candidate => SameCompletion(candidate, metadata)).Skip(1).Any()) return run;
        return run with
        {
            Id = metadata.Id,
            StartedAt = metadata.StartedAt,
            WorkingDirectory = run.WorkingDirectory ?? metadata.WorkingDirectory,
            SessionId = run.SessionId ?? metadata.SessionId,
            PromptFile = run.PromptFile ?? metadata.PromptFile,
            ReportId = run.ReportId ?? metadata.ReportId ?? metadata.Id,
            Summary = run.Summary ?? metadata.Summary
        };
    }

    private IReadOnlyList<OrchestraQueueItem> ReadQueue(IEnumerable<OrchestraRun> live)
    {
        var chatIds = live.Where(run => run.Provider == "chat").Select(run => run.Id).ToHashSet();
        foreach (string id in _queues.Keys.Where(id => !chatIds.Contains(id)).ToArray()) _queues.Remove(id);
        foreach (string id in chatIds)
        {
            // Match the CLI's live-worker list, which excludes orphaned messages after a worker exits.
            if (!_queues.TryGetValue(id, out var queue)) _queues[id] = queue = (new OrchestraJsonLines(), []);
            string path = Path.Combine(DirectoryPath, "chat-queue", id + ".jsonl");
            queue.Reader.Read(path, queue.Items.Clear, (root, _) =>
            {
                if (Display(root, "text") is { } text) queue.Items.Add(new(text, id, Date(root, "at")));
            }, _stop.Token);
        }
        return _queues.Values.SelectMany(queue => queue.Items).OrderBy(item => item.At).ToArray();
    }

    private OrchestraCosInstance[] ReadCosInstances(DateTimeOffset now)
    {
        var config = Path.Combine(DirectoryPath, "cos-instances.json");
        var profileOverride = FullPath(Environment.GetEnvironmentVariable("ORCHESTRA_COS_DIR"));
        OrchestraCosInstance[]? profiles = profileOverride == null
            ? ReadJson(config, root => root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().Select(ReadCosProfile).OfType<OrchestraCosInstance>().ToArray() : null)
            : [new OrchestraCosInstance("A", profileOverride, null, null, null)];
        profiles ??= [new("A", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "chat-on-steroids"), null, null, null)];

        return profiles.Select(profile =>
        {
            string path = Path.Combine(profile.Directory!, "control-api", "endpoint.json");
            var endpoint = ReadJson(path, root =>
                new { Pid = Count(root, "pid"), Port = Port(root, "port") });
            int? pid = endpoint?.Pid is > 0 and var processId &&
                ProcessStart(processId) is { } started && LastWrite(path) is { } written &&
                (started - written).TotalSeconds <= 1 ? processId : null;
            return profile with
            {
                BridgePort = endpoint?.Port ?? profile.BridgePort,
                ProcessId = pid,
                Status = ReadCosLimit(profile, now) ?? (pid != null ? "ready" : "off")
            };
        }).ToArray();
    }

    private OrchestraCosInstance? ReadCosProfile(JsonElement root)
    {
        if (Identifier(root, "name") is not { } name || Text(root, "dir") is not { Length: > 0 } dir) return null;
        string? profile = FullPath(Path.Combine(DirectoryPath, Environment.ExpandEnvironmentVariables(dir)));
        return profile == null ? null : new(name, profile, Port(root, "bridgePort") ?? Port(root, "port"),
            Port(root, "debugPort"), null);
    }

    private string? ReadCosLimit(OrchestraCosInstance profile, DateTimeOffset now)
    {
        string name = profile.Name.ToLowerInvariant();
        string suffix = name == "a" ? "" : "-" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(name));
        foreach (string status in new[] { "exhausted", "no-subscription" })
        {
            string marker = Path.Combine(DirectoryPath, $"chat-{status}{suffix}.json");
            if (ReadJson(marker, root => Date(root, "until") > now &&
                (Text(root, "profile") is not { } dir || PathsEqual(dir, profile.Directory!)) ? status : null) != null)
                return status;
        }
        return null;
    }

    private static int? Port(JsonElement root, string name) =>
        Count(root, name) is > 0 and <= 65535 and var port ? port : null;

    private static T? ReadJson<T>(string file, Func<JsonElement, T?> parse) where T : class =>
        CodexAccounts.Read(file, parse);

    private static string[] Files(string directory, string pattern)
    {
        try { return Directory.GetFiles(directory, pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static DateTimeOffset? LastWrite(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsOrchestraState(string relativePath)
    {
        string name = Path.GetFileName(relativePath);
        string? folder = Path.GetDirectoryName(relativePath);
        return folder switch
        {
            "" => name is "log.jsonl" or CodexAccounts.SlotsFile or CodexAccounts.BudgetFile or "cos-instances.json" or
                "workers" or "chat-out" or "chat-queue" ||
                name.StartsWith("chat-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase),
            "workers" => name == "done" || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase),
            @"workers\done" => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase),
            "chat-out" => name.EndsWith(".md", StringComparison.OrdinalIgnoreCase),
            "chat-queue" => name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void Watch(string directory, Func<string, bool> matches)
    {
        string? parent = directory;
        while (parent != null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
        if (_watchers.TryGetValue(directory, out var current))
        {
            if (current.EnableRaisingEvents && string.Equals(parent, current.Path, StringComparison.OrdinalIgnoreCase)) return;
            current.Dispose();
            _watchers.Remove(directory);
        }
        if (parent == null) return;
        bool watchingTarget = PathsEqual(parent, directory);
        bool IsRelevant(string path) => watchingTarget ? matches(Path.GetRelativePath(directory, path)) :
            directory.StartsWith(path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || PathsEqual(directory, path);

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(parent)
            {
                IncludeSubdirectories = watchingTarget,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                    NotifyFilters.Size
            };
            FileSystemEventHandler changed = (_, args) => { if (IsRelevant(args.FullPath)) Schedule(); };
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (_, args) =>
            {
                if (IsRelevant(args.FullPath) || IsRelevant(args.OldFullPath)) Schedule();
            };
            watcher.Error += (_, _) => Schedule();
            watcher.EnableRaisingEvents = true;
            _watchers[directory] = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
        }
    }

    private void Schedule()
    {
        lock (_scheduleGate)
        {
            if (_disposed) return;
            _pendingSince ??= Stopwatch.GetTimestamp();
            var remaining = MaxDebounce - Stopwatch.GetElapsedTime(_pendingSince.Value);
            _debounce.Change(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < Debounce ? remaining : Debounce,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void ObserveProcesses(HashSet<int> wanted)
    {
        foreach (int pid in _observedProcesses.Keys.Where(pid => !wanted.Contains(pid) || _observedProcesses[pid].HasExited).ToArray())
        {
            _observedProcesses[pid].Dispose();
            _observedProcesses.Remove(pid);
        }
        foreach (int pid in wanted.Where(pid => !_observedProcesses.ContainsKey(pid)))
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(pid);
                process.Exited += (_, _) => Schedule();
                process.EnableRaisingEvents = true;
                _observedProcesses.Add(pid, process);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                process?.Dispose();
            }
        }
    }

    private static DateTimeOffset? ProcessStart(int pid)
    {
        const uint queryLimitedInformation = 0x1000;
        const uint stillActive = 259;
        using var handle = OpenProcess(queryLimitedInformation, 0, pid);
        return !handle.IsInvalid && GetExitCodeProcess(handle, out uint exitCode) != 0 && exitCode == stillActive &&
            GetProcessTimes(handle, out long creation, out _, out _, out _) != 0
            ? DateTimeOffset.FromFileTime(creation).ToUniversalTime() : null;
    }

    [LibraryImport("kernel32.dll")]
    private static partial ulong GetTickCount64();

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, int inherit, int processId);

    [LibraryImport("kernel32.dll")]
    private static partial int GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    private static DateTimeOffset LastBoot() => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64());

    public void Dispose()
    {
        lock (_scheduleGate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            _debounce.Dispose();
        }
        lock (_refreshGate)
        {
            foreach (var watcher in _watchers.Values) watcher.Dispose();
            foreach (var process in _observedProcesses.Values) process.Dispose();
            _watchers.Clear();
            _observedProcesses.Clear();
            _stop.Dispose();
        }
    }
}
