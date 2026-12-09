using System.IO;
using System.Text.Json;
using VNotch.Services.Agents;
using VNotch.Services.ClaudeCode;
using VNotch.Services.Orchestra;
using Xunit;

namespace VNotch.Tests;

public sealed class AgentsSnapshotTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 17, 30, 0, TimeSpan.Zero);

    private static OrchestraRun Run(string id, string provider, string title, DateTimeOffset start) =>
        new(id, provider, provider == "codex" ? "gpt-6.2-sol" : "gpt-6-2", title, "3D-Models", start) { Effort = "high", Pid = 7 };

    private static OrchestraRun Done(OrchestraRun run, DateTimeOffset end, long exit) =>
        run with { EndedAt = end, Exit = exit, Duration = end - run.StartedAt };

    private static AgentsInputs Inputs(IReadOnlyList<OrchestraRun>? active = null, IReadOnlyList<OrchestraRun>? runs = null,
        IReadOnlyList<ClaudeSession>? sessions = null, OrchestraBudget? budget = null,
        IReadOnlyList<OrchestraCosInstance>? cos = null) => new()
    {
        Orchestra = new OrchestraSnapshot(active ?? [], runs ?? [], [], [], [new("A", @"C:\u\.codex-a"), new("B", @"C:\u\.codex")],
            cos ?? [new("A", @"C:\cos", null, null, "ready"), new("B", @"C:\cos-b", null, null, "off")], budget ?? OrchestraBudget.Empty),
        Sessions = sessions ?? [],
        Spans = [],
        PrimarySlot = "B",
        LastActivity = run => Now.AddMinutes(-4),
        ModelOf = session => ("claude-opus-5-5", "xhigh"),
        Now = Now,
        Zone = TimeZoneInfo.Utc,
        ActionsUrl = "http://127.0.0.1:47833/vnotch/agents/action",
        Token = "t0k3n",
    };

    [Theory]
    [InlineData("claude-opus-5-5", "Opus 5.5")]
    [InlineData("claude-sonnet-5-5[1m]", "Sonnet 5.5")]
    [InlineData("claude-haiku-4-5-20251001", "Haiku 4.5")]
    [InlineData("claude-fable-5-2", "Fable 5.2")]
    [InlineData(null, null)]
    public void ClaudeModelNames(string? id, string? display) => Assert.Equal(display, AgentsModelNames.Claude(id));

    [Theory]
    [InlineData("gpt-6.2-sol", "GPT-6.2 Sol")]
    [InlineData("gpt-6-2", "GPT-6.2")]
    [InlineData("gpt-6.1-terra", "GPT-6.1 Terra")]
    [InlineData("custom-model", "custom-model")]
    public void CodexModelNames(string id, string display) => Assert.Equal(display, AgentsModelNames.Codex(id));

    [Fact]
    public void ReadsModelAndEffortFromTranscript()
    {
        string dir = Directory.CreateTempSubdirectory("agents-").FullName;
        string transcript = Path.Combine(dir, "t.jsonl");
        File.WriteAllLines(transcript,
        [
            """{"type":"assistant","message":{"model":"claude-opus-5-5","content":[]}}""",
            """{"type":"user","message":{"role":"user","content":"<command-name>/effort</command-name>\n            <command-message>effort</command-message>\n            <command-args>xhigh</command-args>"}}""",
            """{"type":"assistant","message":{"model":"claude-sonnet-5-5","content":[]}}""",
        ]);
        Assert.Equal(("claude-sonnet-5-5", "xhigh"), ClaudeModelReader.Read(transcript, Path.Combine(dir, "missing.json")));
    }

    [Fact]
    public void FallsBackToSettingsEffort()
    {
        string dir = Directory.CreateTempSubdirectory("agents-").FullName;
        string transcript = Path.Combine(dir, "t.jsonl"), settings = Path.Combine(dir, "settings.json");
        File.WriteAllText(transcript, """{"type":"assistant","message":{"model":"claude-opus-5-5"}}""" + "\n");
        File.WriteAllText(settings, """{"effortLevel":"high","model":"opus"}""");
        Assert.Equal(("claude-opus-5-5", "high"), ClaudeModelReader.Read(transcript, settings));
        Assert.Equal((null, "high"), ClaudeModelReader.Read(null, settings));
    }

    [Fact]
    public void MapsAccountToSlot()
    {
        var onB = Run("codex-1", "codex", "House windows", Now.AddMinutes(-25));
        var onA = Run("codex-2", "codex", "Lamp model", Now.AddMinutes(-5)) with { Account = "A" };
        var s = AgentsSnapshotBuilder.Build(Inputs(active: [onB, onA]));
        Assert.Equal("run", s.Agents.CodexB.State);
        Assert.Equal("House windows", s.Agents.CodexB.Job!.Title);
        Assert.Equal("GPT-6.2 Sol", s.Agents.CodexB.Job.Model);
        Assert.Equal("high", s.Agents.CodexB.Job.Effort);
        Assert.Equal(Now.AddMinutes(-4), s.Agents.CodexB.Job.LastToolAt);
        Assert.Equal("Lamp model", s.Agents.CodexA.Job!.Title);
    }

    [Fact]
    public void CosJobFromChatAccount()
    {
        var chat = Run("chat-1", "chat", "Review lamp model", Now.AddMinutes(-6)) with { ChatAccount = "A", Rounds = 3 };
        var s = AgentsSnapshotBuilder.Build(Inputs(active: [chat]));
        Assert.Equal("run", s.Agents.CosA.State);
        Assert.Equal(3, s.Agents.CosA.Job!.Round);
        Assert.Null(s.Agents.CosA.Job.LastToolAt);
        Assert.Equal("off", s.Agents.CosB.State);
    }

    [Fact]
    public void SlotLimitedWhenExhausted()
    {
        var budget = new OrchestraBudget(null,
            [new("A", new(100, Now.AddMinutes(52)), new(80, null), "red") { BlockedUntil = Now.AddMinutes(52) },
             new("B", new(18, Now.AddHours(3)), new(78, Now.AddDays(5)), "green")], "ready", Now, false);
        var s = AgentsSnapshotBuilder.Build(Inputs(budget: budget,
            cos: [new("A", @"C:\cos", null, null, "exhausted"), new("B", @"C:\cos-b", null, null, "ready")]));
        Assert.Equal("limited", s.Agents.CodexA.State);
        Assert.Equal(Now.AddMinutes(52), s.Agents.CodexA.LimitedUntil);
        Assert.Equal("idle", s.Agents.CodexB.State);
        Assert.Equal(18, s.Limits.CodexB!.FiveHour);
        Assert.Equal(Now.AddDays(5), s.Limits.CodexB.WeekResetsAt);
        Assert.Equal("limited", s.Agents.CosA.State);
        Assert.Equal("ready", s.Agents.CosB.State);
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(124, "failed")]
    [InlineData(130, "failed")]
    [InlineData(3221226505L, "crashed")]
    [InlineData(-1073740791L, "crashed")]
    public void OutcomeFromExit(long exit, string outcome)
    {
        var run = Done(Run("codex-1", "codex", "Shelf", Now.AddMinutes(-30)), Now.AddMinutes(-10), exit);
        var s = AgentsSnapshotBuilder.Build(Inputs(runs: [run]));
        Assert.Equal(outcome, s.RunsToday.CodexB.Single().Outcome);
        Assert.Equal(outcome, s.Agents.CodexB.Last!.Outcome);
    }

    [Fact]
    public void ClaudeStates()
    {
        ClaudeSession Session(string id, ClaudeSessionStatus status) => new()
        {
            Id = id, Cwd = @"C:\Projekte\V-Notch", Status = status, Title = "Rework " + id,
            StartedUtc = Now.UtcDateTime.AddMinutes(-20), LastEventUtc = Now.UtcDateTime.AddSeconds(-10),
        };
        var s = AgentsSnapshotBuilder.Build(Inputs(sessions:
            [Session("w", ClaudeSessionStatus.Working), Session("q", ClaudeSessionStatus.Waiting),
             Session("i", ClaudeSessionStatus.Idle), Session("d", ClaudeSessionStatus.Done)]));
        Assert.Equal(["run", "wait", "idle"], s.Claude.Select(c => c.State));
        Assert.Equal("V-Notch", s.Claude[0].Project);
        Assert.Equal("Opus 5.5", s.Claude[0].Model);
        Assert.Equal("xhigh", s.Claude[0].Effort);
        Assert.Equal(Now.AddSeconds(-10), s.Claude[0].LastToolAt);
    }

    [Fact]
    public void RunsTodayOnlyToday()
    {
        var yesterday = Done(Run("codex-1", "codex", "Old", Now.AddDays(-1).AddHours(-1)), Now.AddDays(-1), 0);
        var today = Done(Run("codex-2", "codex", "New", Now.AddHours(-2)), Now.AddHours(-1), 0);
        var review = Done(Run("codex-3", "codex", "Wächter: New", Now.AddHours(-2)), Now.AddHours(-1), 0);
        var s = AgentsSnapshotBuilder.Build(Inputs(runs: [yesterday, today, review]));
        Assert.Equal(["New"], s.RunsToday.CodexB.Select(r => r.Title));
        Assert.Equal("New", s.Agents.CodexB.Last!.Title);
    }

    [Fact]
    public void SupervisorFindingsToday()
    {
        var finished = Done(Run("chat-1", "chat", "Lamp", Now.AddHours(-3)), Now.AddHours(-2), 0) with { ChatAccount = "B", FindingCount = 2 };
        var active = Run("chat-2", "chat", "Lamp 2", Now.AddMinutes(-5)) with { ChatAccount = "A", FindingCount = 1, Findings = ["Base too thin"] };
        var s = AgentsSnapshotBuilder.Build(Inputs(active: [active], runs: [finished]));
        Assert.Equal(3, s.Supervisor.FindingsToday);
        Assert.Equal(["Base too thin"], s.Supervisor.Open);
    }

    [Fact]
    public void SerializesSchemaV1CamelCase()
    {
        string json = AgentsSnapshotWriter.Serialize(AgentsSnapshotBuilder.Build(Inputs()));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("schema").GetInt32());
        Assert.Equal("t0k3n", doc.RootElement.GetProperty("actions").GetProperty("token").GetString());
        Assert.True(doc.RootElement.GetProperty("agents").TryGetProperty("codexA", out _));
        Assert.True(doc.RootElement.GetProperty("runsToday").TryGetProperty("cosB", out _));
    }

    [Fact]
    public async Task WritesAtomically()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("agents-").FullName, "agents.json");
        int seq = 0;
        using var writer = new AgentsSnapshotWriter(path, () => AgentsSnapshotBuilder.Build(Inputs() with { Token = new string('x', ++seq % 4000) }));
        int bad = 0;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { JsonDocument.Parse(File.ReadAllText(path)).Dispose(); }
                catch (JsonException) { bad++; }
                catch (IOException) { }
            }
        });
        for (int i = 0; i < 200; i++) writer.WriteNow();
        stop.Cancel();
        await reader;
        Assert.Equal(0, bad);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void TestsNeverWriteTheRealSnapshot()
    {
        Assert.StartsWith(Path.GetTempPath(), AgentsSnapshotWriter.DefaultPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SpanRecorderOpensAndClosesWorkingSpans()
    {
        var recorder = new ClaudeSpanRecorder();
        var session = new ClaudeSession { Id = "c1", Status = ClaudeSessionStatus.Working, TurnStartedUtc = Now.UtcDateTime.AddMinutes(-3) };
        recorder.Observe([session], Now);
        Assert.Equal([new AgentsSpan("c1", Now.AddMinutes(-3), null)], recorder.Spans(Now));
        session.Status = ClaudeSessionStatus.Idle;
        recorder.Observe([session], Now.AddMinutes(2));
        Assert.Equal([new AgentsSpan("c1", Now.AddMinutes(-3), Now.AddMinutes(2))], recorder.Spans(Now.AddMinutes(2)));
        Assert.Empty(recorder.Spans(Now.AddHours(25)));
    }
}
