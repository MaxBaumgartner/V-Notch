using System.IO;
using VNotch.Services.ClaudeCode;
using VNotch.Services.Orchestra;

namespace VNotch.Services.Agents;

internal sealed record AgentsInputs
{
    public required OrchestraSnapshot Orchestra { get; init; }
    public required IReadOnlyList<ClaudeSession> Sessions { get; init; }
    public required IReadOnlyList<AgentsSpan> Spans { get; init; }
    /// <summary>The Codex slot a worker without an account field runs on (the one at ~/.codex).</summary>
    public string? PrimarySlot { get; init; }
    /// <summary>Last write of a running Codex worker's session file, or null.</summary>
    public required Func<OrchestraRun, DateTimeOffset?> LastActivity { get; init; }
    /// <summary>Raw model id and effort of a Claude session.</summary>
    public required Func<ClaudeSession, (string? Model, string? Effort)> ModelOf { get; init; }
    public required DateTimeOffset Now { get; init; }
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public required string ActionsUrl { get; init; }
    public required string Token { get; init; }
}

/// <summary>Turns Orchestra state, Claude sessions and budget into the snapshot the Agents app shows.</summary>
internal static class AgentsSnapshotBuilder
{
    public static AgentsSnapshot Build(AgentsInputs inputs)
    {
        var orchestra = inputs.Orchestra;
        var today = TimeZoneInfo.ConvertTime(inputs.Now, inputs.Zone).Date;
        bool IsToday(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, inputs.Zone).Date == today;
        string? Slot(OrchestraRun run) => run.Provider == "codex"
            ? run.Account ?? inputs.PrimarySlot ?? orchestra.Slots.FirstOrDefault()?.Name
            : run.ChatAccount ?? "A";

        var active = orchestra.Active.Where(run => !run.IsReview).ToList();
        var finished = orchestra.Runs.Where(run => !run.IsReview && !run.IsQueueAttempt && run.EndedAt != null).ToList();
        List<AgentsRun> RunsToday(string provider, string slot) => finished
            .Where(run => run.Provider == provider && Slot(run) == slot && IsToday(run.EndedAt!.Value))
            .OrderBy(run => run.StartedAt).Select(ToRun).ToList();
        AgentsRun? LastRun(string provider, string slot) => finished
            .Where(run => run.Provider == provider && Slot(run) == slot)
            .OrderByDescending(run => run.EndedAt).Select(ToRun).FirstOrDefault();
        OrchestraRun? Current(string provider, string slot) => active
            .Where(run => run.Provider == provider && Slot(run) == slot).OrderByDescending(run => run.StartedAt).FirstOrDefault();

        AgentsAgent Codex(string slot)
        {
            var job = Current("codex", slot);
            var budget = orchestra.Budget.Codex.FirstOrDefault(account => account.Name == slot);
            var limitedUntil = LimitedUntil(budget, inputs.Now);
            string state = job != null ? "run" : limitedUntil != null ? "limited" : "idle";
            var agentsJob = job == null ? null : new AgentsJob(job.Id, job.Title, job.Project, AgentsModelNames.Codex(job.Model),
                job.Effort, job.StartedAt, inputs.LastActivity(job), null, null);
            return new(state, job == null ? limitedUntil : null, agentsJob, LastRun("codex", slot));
        }

        AgentsAgent Cos(string name)
        {
            var job = Current("chat", name);
            string? status = orchestra.CosInstances.FirstOrDefault(instance => instance.Name == name)?.Status;
            string state = job != null ? "run" : status switch { "ready" => "ready", "exhausted" => "limited", _ => "off" };
            var agentsJob = job == null ? null : new AgentsJob(job.Id, job.Title, job.Project, AgentsModelNames.Codex(job.Model),
                job.Effort, job.StartedAt, null, job.Rounds > 0 ? job.Rounds : null, null);
            return new(state, null, agentsJob, LastRun("chat", name));
        }

        var chatToday = finished.Where(run => run.Provider == "chat" && IsToday(run.EndedAt!.Value))
            .Concat(active.Where(run => run.Provider == "chat")).ToList();
        var open = active.Where(run => run.Provider == "chat").SelectMany(run => run.Findings).Take(5).ToArray();

        return new AgentsSnapshot(1, inputs.Now, new AgentsActions(inputs.ActionsUrl, inputs.Token),
            new AgentsLimits(Limit(orchestra.Budget.Claude), Limit(Account(orchestra.Budget, "A")), Limit(Account(orchestra.Budget, "B"))),
            inputs.Sessions.Where(session => session.Status != ClaudeSessionStatus.Done).Select(session => Claude(session, inputs)).ToArray(),
            new AgentsAgents(Codex("A"), Codex("B"), Cos("A"), Cos("B")),
            new AgentsSupervisor(chatToday.Sum(run => run.FindingCount), open),
            orchestra.Queue.Count,
            new AgentsRunsToday([], RunsToday("codex", "A"), RunsToday("codex", "B"), RunsToday("chat", "A"), RunsToday("chat", "B")),
            inputs.Spans);
    }

    internal static string Outcome(long? exit) => exit switch
    {
        0 => "ok",
        null => "crashed",
        3221226505 or -1073740791 or < 0 or >= 0xC0000000 => "crashed",
        _ => "failed"
    };

    private static AgentsRun ToRun(OrchestraRun run) =>
        new(run.Id, run.Title, run.Project, run.StartedAt, run.EndedAt!.Value, Outcome(run.Exit));

    private static AgentsClaudeSession Claude(ClaudeSession session, AgentsInputs inputs)
    {
        var (model, effort) = inputs.ModelOf(session);
        string project = Path.GetFileName(session.Cwd.TrimEnd('\\', '/'));
        string state = session.Status switch
        {
            ClaudeSessionStatus.Working => "run",
            ClaudeSessionStatus.Waiting => "wait",
            _ => "idle"
        };
        return new(session.Id, string.IsNullOrWhiteSpace(session.Title) ? (project.Length > 0 ? project : "Claude") : session.Title!,
            project, AgentsModelNames.Claude(model), effort, state, Utc(session.TurnStartedUtc ?? session.StartedUtc),
            session.LastEventUtc == default ? null : Utc(session.LastEventUtc), session.TranscriptPath);
    }

    private static OrchestraBudgetAccount? Account(OrchestraBudget budget, string name) =>
        budget.Codex.FirstOrDefault(account => account.Name == name);

    private static AgentsLimit? Limit(OrchestraBudgetAccount? account) =>
        account is { FiveHour: null, Week: null } or null ? null
            : new(account.FiveHour?.Used ?? 0, account.FiveHour?.ResetsAt, account.Week?.Used ?? 0, account.Week?.ResetsAt);

    private static DateTimeOffset? LimitedUntil(OrchestraBudgetAccount? account, DateTimeOffset now)
    {
        if (account == null) return null;
        if (account.BlockedUntil > now) return account.BlockedUntil;
        if (account.FiveHour?.Used >= 100) return account.FiveHour.ResetsAt ?? now;
        if (account.Week?.Used >= 100) return account.Week.ResetsAt ?? now;
        return null;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
