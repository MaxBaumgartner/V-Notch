namespace VNotch.Services.Orchestra;

internal sealed record OrchestraRun(string Id, string Provider, string Model, string Title, string Project,
    DateTimeOffset StartedAt)
{
    public string? WorkingDirectory { get; init; }
    public string? Account { get; init; }
    public string? Effort { get; init; }
    public string? ChatAccount { get; init; }
    public string? FallbackFrom { get; init; }
    public string? Supervisor { get; init; }
    public string? SessionId { get; init; }
    public string? PromptFile { get; init; }
    public string? ReportId { get; init; }
    public string? Summary { get; init; }
    public int? Pid { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public long? Exit { get; init; }
    public TimeSpan Duration { get; init; }
    public int Rounds { get; init; }
    public int Queued { get; init; }
    public int Reviews { get; init; }
    public int FindingCount { get; init; }
    public IReadOnlyList<string> Findings { get; init; } = [];
    public bool IsActive => EndedAt == null;
    public bool IsQueueAttempt => Provider == "chat" && Exit == 3 && Duration < TimeSpan.FromSeconds(2);
    public bool IsReview => Title.StartsWith("Wächter:", StringComparison.OrdinalIgnoreCase);
}

internal sealed record OrchestraSlot(string Name, string Home);
internal sealed record OrchestraCosInstance(string Name, string? Directory, int? BridgePort, int? DebugPort, string? Status)
{
    public int? ProcessId { get; init; }
}
internal sealed record OrchestraQueueItem(string Text, string? WorkerId, DateTimeOffset? At);
internal sealed record OrchestraReport(string Id, DateTimeOffset ModifiedAt);
internal sealed record OrchestraHistoryEntry(string Kind, string Text, DateTimeOffset? At);
internal sealed record OrchestraSession(string Id, string WorkingDirectory, string Path, DateTimeOffset StartedAt,
    string? Originator = null);

internal sealed record OrchestraBudgetWindow(double Used, DateTimeOffset? ResetsAt);
internal sealed record OrchestraBudgetAccount(string Name, OrchestraBudgetWindow? FiveHour, OrchestraBudgetWindow? Week,
    string? Light)
{
    public DateTimeOffset? AsOf { get; init; }
    public DateTimeOffset? BlockedUntil { get; init; }
}
internal sealed record OrchestraBudget(OrchestraBudgetAccount? Claude, IReadOnlyList<OrchestraBudgetAccount> Codex,
    string? ChatStatus, DateTimeOffset? UpdatedAt, bool CachedStale)
{
    public static OrchestraBudget Empty { get; } = new(null, [], null, null, false);
    public bool Stale => CachedStale || UpdatedAt is { } updated && DateTimeOffset.UtcNow - updated >= TimeSpan.FromMinutes(1);
}

internal sealed record OrchestraSnapshot(IReadOnlyList<OrchestraRun> Active, IReadOnlyList<OrchestraRun> Runs,
    IReadOnlyList<OrchestraRun> QueueAttempts, IReadOnlyList<OrchestraQueueItem> Queue, IReadOnlyList<OrchestraSlot> Slots,
    IReadOnlyList<OrchestraCosInstance> CosInstances, OrchestraBudget Budget)
{
    public static OrchestraSnapshot Empty { get; } = new([], [], [], [], [], [], OrchestraBudget.Empty);
    public IReadOnlyList<OrchestraReport> Reports { get; init; } = [];
}
