using VNotch.Services.Peripherals;
using Xunit;

namespace VNotch.Tests;

/// <summary>The sensitivity calculator's arithmetic and when the mouse's battery calls for a note.</summary>
public sealed class MouseExtrasTests
{
    private static SensGame Game(string name) => SensMath.Games.Single(g => g.Name == name);

    [Fact]
    public void SensitivityTurnsIntoEdpiDistanceAndOtherGames()
    {
        // Valorant 0.4 at 800 DPI: eDPI 320, a full turn in about 40.8 cm, and 1.27 in CS2 for the same feel.
        Assert.Equal(320, SensMath.Edpi(800, 0.4));
        Assert.Equal(40.8, SensMath.CmPer360(800, 0.4, Game("Valorant").Yaw), 1);
        Assert.Equal(1.2727, SensMath.Convert(0.4, Game("Valorant"), Game("CS2")), 3);
        Assert.Equal(0.4, SensMath.Convert(1.2727, Game("CS2"), Game("Valorant")), 3);
        Assert.Equal(SensMath.CmPer360(1600, 0.4, Game("Valorant").Yaw),
            SensMath.CmPer360(1600, SensMath.Convert(0.4, Game("Valorant"), Game("Overwatch 2")), Game("Overwatch 2").Yaw), 6);
        Assert.Equal(0, SensMath.CmPer360(0, 0.4, 0.07));
    }

    [Theory]
    [InlineData("0.4", true, 0.4)]
    [InlineData("0,4", true, 0.4)]
    [InlineData(" 1.25 ", true, 1.25)]
    [InlineData("0", false, 0)]
    [InlineData("-1", false, 0)]
    [InlineData("abc", false, 0)]
    [InlineData("", false, 0)]
    public void SensitivityIsTypedWithAPointOrAComma(string text, bool valid, double value)
    {
        Assert.Equal(valid, SensMath.TryParse(text, out double sens));
        if (valid) Assert.Equal(value, sens, 6);
    }

    [Fact]
    public void TheBatteryNotesOnceAt15AndAt5AndWhenACharge()
    {
        var alerts = new MouseBatteryAlerts();
        Assert.Null(alerts.Next(50, MouseBatteryAlerts.Normal));
        Assert.Equal(MouseBatteryAlert.Low, alerts.Next(15, MouseBatteryAlerts.Normal));
        Assert.Null(alerts.Next(14, MouseBatteryAlerts.Normal));
        Assert.Null(alerts.Next(16, MouseBatteryAlerts.Normal));
        Assert.Equal(MouseBatteryAlert.VeryLow, alerts.Next(5, MouseBatteryAlerts.Normal));
        Assert.Null(alerts.Next(3, MouseBatteryAlerts.Normal));

        // Charging: no notes, and the charge's end is told once.
        Assert.Null(alerts.Next(40, MouseBatteryAlerts.Charging));
        Assert.Equal(MouseBatteryAlert.Full, alerts.Next(100, MouseBatteryAlerts.FullyCharged));
        Assert.Null(alerts.Next(100, MouseBatteryAlerts.FullyCharged));

        // Run down again: due again.
        Assert.Null(alerts.Next(60, MouseBatteryAlerts.Normal));
        Assert.Equal(MouseBatteryAlert.Low, alerts.Next(12, MouseBatteryAlerts.Normal));
    }

    [Fact]
    public void AFullReportRightAfterOpeningIsNoFinishedCharge()
    {
        // The receiver may claim 100 % first thing; no charge was seen, so nothing to tell.
        var alerts = new MouseBatteryAlerts();
        Assert.Null(alerts.Next(100, MouseBatteryAlerts.FullyCharged));
        // Starting low: one note.
        Assert.Equal(MouseBatteryAlert.Low, new MouseBatteryAlerts().Next(9, MouseBatteryAlerts.Normal));
    }

    [Theory]
    [InlineData(29, MouseBatteryAlerts.Normal, true)]
    [InlineData(4, MouseBatteryAlerts.Normal, true)]
    [InlineData(30, MouseBatteryAlerts.Normal, false)]
    [InlineData(12, MouseBatteryAlerts.Charging, false)]
    [InlineData(100, MouseBatteryAlerts.FullyCharged, false)]
    [InlineData(-1, MouseBatteryAlerts.Normal, false)]
    public void TheRestingNotchShowsTheBatteryRingOnlyWhileItRunsLow(int percent, byte status, bool shows) =>
        Assert.Equal(shows, MouseBatteryAlerts.ShowsRing(percent, status));
}
