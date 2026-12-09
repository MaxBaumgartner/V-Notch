using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using VNotch.Services.ClaudeCode;

namespace VNotch.Services.Orchestra;

internal static partial class OrchestraParsing
{
    [GeneratedRegex(@"(?i)[\p{L}\p{N}.!#$%&'*+/=?^_{}|~-]+@[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?(?:\.[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?)+", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    public static string MaskEmails(string value) => EmailPattern().Replace(value, "[email hidden]");
    public static bool SafeId(string? value) => value != null && IdentifierPattern().IsMatch(value);

    internal static IReadOnlyList<OrchestraSlot> ParseSlots(JsonElement root) =>
        CodexAccounts.ParseSlots(root).Where(slot => SafeId(slot.Name))
            .Select(slot => (slot.Name, Home: FullPath(slot.Home))).Where(slot => slot.Home != null)
            .Select(slot => new OrchestraSlot(slot.Name, slot.Home!)).ToArray();

    internal static OrchestraRun? ParseLog(JsonElement root, string sourceId)
    {
        if (Date(root, "ts") is not { } end || Number(root, "durationSec") is not { } seconds ||
            seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds ||
            Integer(root, "exit") is not { } exit) return null;
        var duration = TimeSpan.FromSeconds(seconds);
        if (duration > end.UtcDateTime - DateTime.MinValue) return null;
        string id = Identifier(root, "id") ?? sourceId;
        return ParseRun(root, id, Date(root, "startedAt") ?? end - duration) is { } run
            ? run with { EndedAt = end, Exit = exit, Duration = duration }
            : null;
    }

    internal static OrchestraRun? ParseWorker(JsonElement root, bool finished = false)
    {
        if (Identifier(root, "id") is not { } id || Date(root, "startedAt") is not { } start ||
            ParseRun(root, id, start) is not { } run) return null;
        if (!finished) return run.Pid is > 0 ? run : null;
        if (Date(root, "endedAt") is not { } end || Integer(root, "exit") is not { } exit || end < start) return null;
        return run with { EndedAt = end, Exit = exit, Duration = end - start };
    }

    internal static bool IsLive(OrchestraRun run, DateTimeOffset boot, Func<int, DateTimeOffset?> processStart) =>
        run is { IsActive: true, Pid: > 0 } && run.StartedAt > boot &&
        processStart(run.Pid.Value) is { } started && (started - run.StartedAt).TotalSeconds <= 1;

    private static OrchestraRun? ParseRun(JsonElement root, string id, DateTimeOffset start)
    {
        string? provider = Text(root, "provider");
        string? title = Display(root, "title");
        if (provider is not ("codex" or "chat") || string.IsNullOrWhiteSpace(title)) return null;
        string[] findings = Elements(root, "findings").Select(value => value.ValueKind == JsonValueKind.String
                ? value.GetString() : Text(value, "text"))
            .Where(value => !string.IsNullOrWhiteSpace(value)).Take(5).Select(value => MaskEmails(value!)).ToArray();
        return new(id, provider, Display(root, "model") ?? "", title, Display(root, "project") ?? "", start)
        {
            WorkingDirectory = FullPath(Text(root, "dir") ?? Text(root, "cwd")),
            Account = Identifier(root, "account"),
            Effort = Display(root, "effort"),
            ChatAccount = Identifier(root, "chatAccount"),
            FallbackFrom = Display(root, "fallbackFrom"),
            Supervisor = Display(root, "supervisor"),
            SessionId = Identifier(root, "sessionId"),
            PromptFile = FullPath(Text(root, "promptFile")),
            ReportId = Identifier(root, "reportId"),
            Summary = Display(root, "summary"),
            Pid = Count(root, "pid") is > 0 and var pid ? pid : null,
            Rounds = Count(root, "rounds"),
            Queued = Count(root, "queued"),
            Reviews = Count(root, "reviews"),
            FindingCount = Math.Max(Count(root, "findings"), findings.Length),
            Findings = findings
        };
    }

    internal static OrchestraBudget ParseBudget(JsonElement root, string? defaultCodexName)
    {
        var codex = Elements(root, "codexAccounts").Select(entry => BudgetAccount(entry, Identifier(entry, "name")))
            .OfType<OrchestraBudgetAccount>().ToArray();
        if (codex.Length == 0 && BudgetAccount(Property(root, "codex"), defaultCodexName ?? "Codex") is { } single)
            codex = [single];
        return new(BudgetAccount(Property(root, "claude"), "Claude"), codex,
            Display(Property(root, "chat"), "status"), Date(root, "updatedAt"),
            Property(root, "stale").ValueKind == JsonValueKind.True);
    }

    private static OrchestraBudgetAccount? BudgetAccount(JsonElement root, string? name) =>
        root.ValueKind == JsonValueKind.Object && name != null
            ? new(name, Window(Property(root, "fiveHour")), Window(Property(root, "week")), Display(root, "light"))
            {
                AsOf = Date(root, "asOf"),
                BlockedUntil = Date(root, "blocked")
            }
            : null;

    private static OrchestraBudgetWindow? Window(JsonElement root) => Number(root, "used") is { } used
        ? new(Math.Clamp(used, 0, 100), Date(root, "resetsAt")) : null;

    internal static string? FullPath(string? value)
    {
        try { return value != null && Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) : null; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal static string? Identifier(JsonElement root, string field) =>
        Text(root, field) is { } id && SafeId(id) ? id : null;

    internal static string? Display(JsonElement root, string field) =>
        Text(root, field) is { } value ? MaskEmails(value) : null;

    internal static string? Text(JsonElement root, string field)
    {
        var value = Property(root, field);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static DateTimeOffset? Date(JsonElement root, string field) =>
        DateTimeOffset.TryParse(Text(root, field), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value.ToUniversalTime() : null;

    internal static int Count(JsonElement root, string field) => Integer(root, field) is > 0 and <= int.MaxValue and var value
        ? (int)value : 0;

    private static long? Integer(JsonElement root, string field)
    {
        var value = Property(root, field);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;
    }

    private static double? Number(JsonElement root, string field)
    {
        var value = Property(root, field);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
            ? number : null;
    }

    internal static JsonElement Property(JsonElement root, string field) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(field, out var value) ? value : default;

    internal static IEnumerable<JsonElement> Elements(JsonElement root, string field)
    {
        var value = Property(root, field);
        if (value.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in value.EnumerateArray()) yield return item;
    }
}
