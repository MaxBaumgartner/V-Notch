using System.IO;
using System.Text.Json;
using VNotch.Services.Orchestra;
using Xunit;

namespace VNotch.Tests;

public sealed class OrchestraParsingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("chat", 3, 1.999, true)]
    [InlineData("chat", 3, 2, false)]
    [InlineData("chat", 0, 1, false)]
    [InlineData("chat", 3, 60, false)]
    [InlineData("codex", 3, 1, false)]
    [InlineData("codex", 124, 1200, false)]
    [InlineData("codex", 3221226505L, 123, false)]
    public void ReadsExitCodesWithoutCountingFailedChatStartsAsRuns(string provider, long exit, double seconds, bool queued)
    {
        var root = JsonSerializer.SerializeToElement(new
        {
            ts = Now, provider, model = "sol", title = "Build", project = "Example",
            durationSec = seconds, exit, account = "B", chatAccount = "A", fallbackFrom = "codex",
            supervisor = "sol", rounds = 4, reviews = 3, findings = 6, queued = 1
        });

        var run = OrchestraParsing.ParseLog(root, "log-0");

        Assert.NotNull(run);
        Assert.Equal(queued, run.IsQueueAttempt);
        Assert.Equal(exit, run.Exit);
        Assert.Equal(Now, run.EndedAt);
        Assert.Equal(Now.AddSeconds(-seconds), run.StartedAt);
        Assert.Equal("B", run.Account);
        Assert.Equal("A", run.ChatAccount);
        Assert.Equal("codex", run.FallbackFrom);
        Assert.Equal(4, run.Rounds);
        Assert.Equal(3, run.Reviews);
        Assert.Equal(6, run.FindingCount);
        Assert.Equal(1, run.Queued);
    }

    [Fact]
    public void ReadsEffortFromWorkerAndLog()
    {
        var worker = JsonSerializer.SerializeToElement(new
        {
            id = "codex-1-ab12", provider = "codex", model = "gpt-6.2-sol", title = "Build", project = "Example",
            startedAt = Now, pid = 42, effort = "xhigh"
        });
        var log = JsonSerializer.SerializeToElement(new
        {
            ts = Now, provider = "chat", model = "gpt-6-2", title = "Build", project = "Example", durationSec = 60, exit = 0,
            effort = "high"
        });

        Assert.Equal("xhigh", OrchestraParsing.ParseWorker(worker)!.Effort);
        Assert.Equal("high", OrchestraParsing.ParseLog(log, "log-0")!.Effort);
    }

    [Fact]
    public void WorkerMustStartAfterBootAndMatchTheLivePid()
    {
        var worker = OrchestraParsing.ParseWorker(JsonSerializer.SerializeToElement(new
        {
            id = "chat-1", provider = "chat", title = "Build", pid = 123, startedAt = Now
        }));
        Assert.NotNull(worker);

        DateTimeOffset boot = Now.AddHours(-2);
        Assert.True(OrchestraParsing.IsLive(worker, boot, pid => pid == 123 ? Now.AddSeconds(-1) : null));
        Assert.False(OrchestraParsing.IsLive(worker, Now, _ => Now));
        Assert.False(OrchestraParsing.IsLive(worker, Now.AddMinutes(1), _ => Now));
        Assert.False(OrchestraParsing.IsLive(worker, boot, _ => null));
        Assert.False(OrchestraParsing.IsLive(worker, boot, _ => Now.AddSeconds(3)));
    }

    [Fact]
    public void MatchesCodexSessionByStartAndFullWorkingDirectory()
    {
        var run = new OrchestraRun("run-1", "codex", "sol", "Build", "Example", Now)
        {
            WorkingDirectory = @"C:\Projects\Example\"
        };
        var actual = new OrchestraSession("actual", @"c:\projects\example", "correct-file", Now.AddSeconds(4), "codex_exec");
        OrchestraSession[] sessions =
        [
            new("wrong-dir", @"C:\Other\Example", "other-file", Now, "codex_exec"),
            new("wrong-time", @"C:\Projects\Example", "old-file", Now.AddHours(-1), "codex_exec"),
            new("interactive", @"C:\Projects\Example", "interactive-file", Now, "Codex Desktop"),
            actual
        ];

        Assert.Equal(actual, OrchestraData.MatchSession(run, sessions));
        Assert.Null(OrchestraData.MatchSession(run with { WorkingDirectory = null }, sessions));
        Assert.Equal(actual, OrchestraData.MatchSession(run with { WorkingDirectory = null }, [actual]));
    }

    [Fact]
    public void MasksEmailInDisplayTextAndIgnoresAccountEmailField()
    {
        const string address = "Dev.Team+work@testing.example";
        var slots = OrchestraParsing.ParseSlots(JsonSerializer.SerializeToElement(new[]
        {
            new { name = "A", home = @"C:\Profiles\CodexA", email = address },
            new { name = address, home = @"C:\Profiles\Invalid", email = "other@testing.example" }
        }));
        var worker = OrchestraParsing.ParseWorker(JsonSerializer.SerializeToElement(new
        {
            id = "codex-123", provider = "codex", title = $"Owner ({address})",
            summary = "Write to another@testing.example.", account = address, pid = 123, startedAt = Now
        }));

        Assert.Equal(new("A", @"C:\Profiles\CodexA"), Assert.Single(slots));
        Assert.DoesNotContain(address, JsonSerializer.Serialize(slots), StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(worker);
        Assert.Null(worker.Account);
        Assert.Equal("Owner ([email hidden])", worker.Title);
        Assert.Equal("Write to [email hidden].", worker.Summary);
    }

    [Fact]
    public void IncrementalJsonLinesKeepsPartialRecordsAndResetsAfterReplacement()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "orchestra-jsonl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "log.jsonl");
        var reader = new OrchestraJsonLines();
        var records = new List<string>();
        void Read() => reader.Read(file, records.Clear, (entry, _) => records.Add(entry.GetProperty("value").GetString()!));
        try
        {
            File.WriteAllText(file, "{\"value\":\"first\"}\n{\"value\":\"incomp");
            Read();
            Assert.Equal(["first"], records);
            File.AppendAllText(file, "lete\"}\nmalformed\n{\"value\":\"third\"}\n");
            Read();
            Read();
            Assert.Equal(["first", "incomplete", "third"], records);

            var replacement = Path.Combine(directory, "replacement.jsonl");
            File.WriteAllText(replacement, $"{{\"value\":\"{new string('x', 160)}\"}}\n");
            File.Move(replacement, file, overwrite: true);
            Read();
            Assert.Equal(new string('x', 160), Assert.Single(records));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
