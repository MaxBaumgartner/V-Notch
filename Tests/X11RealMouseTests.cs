using VNotch.Services.Peripherals;
using Xunit;
using Xunit.Abstractions;

namespace VNotch.Tests;

/// <summary>Runs only on a machine with an Attack Shark X11 plugged in and VNOTCH_REAL_X11=1 set.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RealX11FactAttribute : FactAttribute
{
    public RealX11FactAttribute()
    {
        if (Environment.GetEnvironmentVariable("VNOTCH_REAL_X11") != "1")
            Skip = "Needs an Attack Shark X11 and VNOTCH_REAL_X11=1; it only reads, but reads a real mouse.";
    }
}

/// <summary>
/// The real receiver through the real code path: found, read with the grant and the reports' own lengths, parsed.
/// Read only: nothing but read grants goes to the mouse. The mouse has to be awake (moved) while it runs.
/// </summary>
public sealed class X11RealMouseTests(ITestOutputHelper output)
{
    [RealX11Fact]
    public void KeyboardsAreListedByTheirOwnNames()
    {
        var names = HidDevices.KeyboardNames([X11Protocol.VendorId]);
        output.WriteLine("keyboards: " + string.Join(" | ", names));
        Assert.All(names, name => Assert.False(string.IsNullOrWhiteSpace(name)));
    }

    [RealX11Fact]
    public async Task TheRealMouseReadsLikeTheOfficialAppShowsIt()
    {
        using var mouse = new X11Mouse();
        var until = DateTime.UtcNow.AddSeconds(45);
        do
        {
            await mouse.RefreshAsync();
            if (mouse.State.Answering && mouse.State.Dpi != null) break;
            await Task.Delay(1500);
        } while (DateTime.UtcNow < until);

        var state = mouse.State;
        Assert.True(state.Found, "receiver not found");
        Assert.True(state.Answering, "the mouse did not answer (asleep?)");
        var dpi = state.Dpi!;
        output.WriteLine($"{(state.Wired ? "cable" : "2.4 GHz")}, profile {state.ProfileId}, stage {dpi.CurrentStage} of {dpi.ActiveStages.Count}: " +
            string.Join(" ", dpi.ActiveStages.Select(dpi.Dpi)) + $", angle snap {dpi.AngleSnap}, ripple {dpi.RippleControl}");
        output.WriteLine($"polling {state.Polling?.Rate} Hz");
        if (state.Lighting is { } light)
            output.WriteLine($"light {light.Mode} speed {light.Speed} brightness {light.Brightness}, sleep {light.SleepMinutes} min, deep sleep {light.DeepSleepMinutes} min, key response {light.KeyResponseMs} ms");
        if (state.Buttons is { } buttons)
            output.WriteLine("buttons " + string.Join(", ", X11ButtonSettings.PhysicalSlots.Select(s => $"{s}={buttons[s].Action:X2}")));
        Assert.All(dpi.ActiveStages, stage => Assert.InRange(dpi.Dpi(stage), X11Protocol.MinDpi, X11Protocol.MaxDpi));
        Assert.Contains(state.Polling!.Rate, X11PollingSettings.Rates);
        Assert.NotNull(state.Lighting);
        Assert.Equal(X11ButtonAction.Left, state.Buttons![X11ButtonSettings.LeftSlot].Action);
    }
}
