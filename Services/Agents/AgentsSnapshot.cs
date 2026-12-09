namespace VNotch.Services.Agents;

// Schema v1 of %LOCALAPPDATA%\V-Notch\agents.json, read by the Agents app. Serialized camelCase.

internal sealed record AgentsSnapshot(int Schema, DateTimeOffset UpdatedAt, AgentsActions Actions, AgentsLimits Limits,
    IReadOnlyList<AgentsClaudeSession> Claude, AgentsAgents Agents, AgentsSupervisor Supervisor, int Queue,
    AgentsRunsToday RunsToday, IReadOnlyList<AgentsSpan> ClaudeSpans);

internal sealed record AgentsActions(string Url, string Token);

internal sealed record AgentsLimit(double FiveHour, DateTimeOffset? ResetsAt, double Week, DateTimeOffset? WeekResetsAt);

internal sealed record AgentsLimits(AgentsLimit? Claude, AgentsLimit? CodexA, AgentsLimit? CodexB);

/// <summary>State is run, wait or idle.</summary>
internal sealed record AgentsClaudeSession(string Id, string Title, string Project, string? Model, string? Effort, string State,
    DateTimeOffset StartedAt, DateTimeOffset? LastToolAt, string? TranscriptPath);

internal sealed record AgentsJob(string Id, string Title, string Project, string? Model, string? Effort, DateTimeOffset StartedAt,
    DateTimeOffset? LastToolAt, int? Round, int? Of);

/// <summary>Outcome is ok, failed or crashed.</summary>
internal sealed record AgentsRun(string Id, string Title, string Project, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    string Outcome);

/// <summary>State is run, idle, ready, limited or off.</summary>
internal sealed record AgentsAgent(string State, DateTimeOffset? LimitedUntil, AgentsJob? Job, AgentsRun? Last);

internal sealed record AgentsAgents(AgentsAgent CodexA, AgentsAgent CodexB, AgentsAgent CosA, AgentsAgent CosB);

internal sealed record AgentsSupervisor(int FindingsToday, IReadOnlyList<string> Open);

internal sealed record AgentsRunsToday(IReadOnlyList<AgentsRun> Claude, IReadOnlyList<AgentsRun> CodexA,
    IReadOnlyList<AgentsRun> CodexB, IReadOnlyList<AgentsRun> CosA, IReadOnlyList<AgentsRun> CosB);

internal sealed record AgentsSpan(string Id, DateTimeOffset From, DateTimeOffset? To);
