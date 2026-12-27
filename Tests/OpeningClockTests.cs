using System.Diagnostics;
using VNotch.Services.Spotlight;
using Xunit;

namespace VNotch.Tests;

public sealed class OpeningClockTests
{
    [Fact]
    public void ALineNamesTheSlowStepsAndTheWholeTime()
    {
        var clock = new OpeningClock();
        // Pressed two seconds ago: the first step carries that time.
        clock.Start(Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency);
        clock.Mark("wait");
        clock.Mark("quick");
        string line = Assert.IsType<string>(clock.Finish());
        Assert.StartsWith("Moving 2", line);
        Assert.Contains("(wait 2", line);
        Assert.DoesNotContain("quick", line);
    }

    [Fact]
    public void OneOpeningMakesOneLine()
    {
        var clock = new OpeningClock();
        Assert.Null(clock.Finish());
        clock.Start(0);
        Assert.NotNull(clock.Finish());
        Assert.Null(clock.Finish());
    }
}
