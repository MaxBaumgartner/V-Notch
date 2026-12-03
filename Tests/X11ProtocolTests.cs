using System.Buffers.Binary;
using VNotch.Services.Peripherals;
using Xunit;

namespace VNotch.Tests;

/// <summary>
/// The Attack Shark X11's feature reports, byte for byte: the documented defaults read and written, each change
/// touching only its own bytes and the checksum, and the firmware report 0x10 nowhere to send.
/// </summary>
public sealed class X11ProtocolTests
{
    /// <summary>A read of report 0x04: six stages (800 to 18 000), stage 2 active, Ripple Control on.</summary>
    internal static byte[] DpiRead(int current = 2)
    {
        var raw = new byte[0x38];
        raw[0] = 0x04;
        raw[1] = 0x38;
        raw[2] = 0x01;
        raw[4] = 0x01;
        raw[5] = 0x3F;
        int[] stages = [800, 1600, 2400, 3200, 5000, 18000];
        for (int i = 0; i < stages.Length; i++)
        {
            var (low, high, doubled) = X11Protocol.EncodeDpi(stages[i]);
            raw[8 + i] = low;
            raw[16 + i] = high;
            if (doubled) { raw[6] |= (byte)(1 << i); raw[7] |= (byte)(1 << i); }
        }
        raw[24] = (byte)current;
        byte[] colours = [0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0, 0, 0xFF, 0xFF, 0xFF, 0, 0xFF, 0xFF, 0x40, 0, 0xFF, 0xFF, 0xFF];
        colours.CopyTo(raw, 25);
        raw[49] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(50), (ushort)X11Protocol.Sum(raw.AsSpan(3, 47)));
        return raw;
    }

    /// <summary>A read of report 0x05: static green, speed 3, brightness 8, sleep after 30 s, deep sleep after 10 min, 8 ms.</summary>
    internal static byte[] LightingRead()
    {
        byte[] raw = [0x05, 0x0F, 0x01, 0x10, 0x03, 0xA8, 0x00, 0xFF, 0x00, 0x01, 0x04, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(11), (ushort)X11Protocol.Sum(raw.AsSpan(3, 8)));
        return raw;
    }

    internal static byte[] PollingRead() => [0x06, 0x09, 0x01, 0x01, 0xFE, 0, 0, 0, 0];

    internal static byte[] ProfileRead() => [0x0C, 0x0A, 0x01, 0xFE, 0x01, 0xFE, 0, 0, 0, 0];

    /// <summary>The default mapping as firmware that keeps the written order returns it: left, right, wheel, DPI, front, rear, scroll.</summary>
    internal static byte[] ButtonsReadInOrder() => WithButtonChecksum(
        [0x08, 0x3B, 0x01, 0x02, 0, 0, 0x03, 0, 0, 0x04, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x0D, 0, 0, 0x06, 0, 0, 0x05, 0, 0,
         0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x09, 0, 0, 0x0A, 0, 0, 0, 0]);

    /// <summary>The documented read-back of the default mapping on reordering firmware (mode key in read slot 7).</summary>
    internal static byte[] ButtonsRead() => WithButtonChecksum(
        [0x08, 0x3B, 0x01, 0x02, 0, 0, 0x03, 0, 0, 0x04, 0, 0, 0x01, 0, 0, 0x06, 0, 0, 0x05, 0, 0, 0x3C, 0, 0, 0x0D, 0, 0,
         0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x0A, 0, 0, 0x09, 0, 0, 0, 0]);

    internal static byte[] WithButtonChecksum(byte[] raw)
    {
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(57), (ushort)X11Protocol.Sum(raw.AsSpan(3, 54)));
        return raw;
    }

    [Theory]
    [InlineData(50)]
    [InlineData(800)]
    [InlineData(1600)]
    [InlineData(2400)]
    [InlineData(3200)]
    [InlineData(5000)]
    [InlineData(10000)]
    [InlineData(10100)]
    [InlineData(12000)]
    [InlineData(12100)]
    [InlineData(16000)]
    [InlineData(18000)]
    public void EveryDpiStepReadsBackAsWritten(int dpi)
    {
        var (low, high, doubled) = X11Protocol.EncodeDpi(dpi);
        Assert.Equal(dpi, X11Protocol.DecodeDpi(low, high, doubled));
    }

    [Fact]
    public void TheSensorStepsMatchTheDocumentedBytes()
    {
        // The documented default stages: 800, 1600, 2400, 3200, 5000 and 22 000 (above 12 000 halved with the flag).
        Assert.Equal(((byte)0x12, (byte)0, false), X11Protocol.EncodeDpi(800));
        Assert.Equal(((byte)0x25, (byte)0, false), X11Protocol.EncodeDpi(1600));
        Assert.Equal(((byte)0x38, (byte)0, false), X11Protocol.EncodeDpi(2400));
        Assert.Equal(((byte)0x4B, (byte)0, false), X11Protocol.EncodeDpi(3200));
        Assert.Equal(((byte)0x75, (byte)0, false), X11Protocol.EncodeDpi(5000));
        Assert.Equal(18000, X11Protocol.MaxDpi);
        // 18 000 as the official app stores it: 9 000 (0xD3) with the double flag in both bytes.
        Assert.Equal(((byte)0xD3, (byte)0, true), X11Protocol.EncodeDpi(18000));
        Assert.Equal(18000, X11DpiSettings.Parse(DpiRead())!.Dpi(6));
        Assert.Equal(new byte[] { 0x20, 0x20 }, DpiRead()[6..8]);
        // Above 10 000 always through the doubled path: 11 000 is 5 500 doubled.
        Assert.Equal(X11Protocol.EncodeDpi(5500).Low, X11Protocol.EncodeDpi(11000).Low);
        Assert.True(X11Protocol.EncodeDpi(11000).Double);
        Assert.Equal(1650, X11Protocol.SnapDpi(1625));
        Assert.Equal(50, X11Protocol.SnapDpi(0));
        Assert.Equal(18000, X11Protocol.SnapDpi(30000));
    }

    [Fact]
    public void ADpiChangeTouchesOnlyItsStageAndTheChecksum()
    {
        byte[] read = DpiRead();
        var dpi = X11DpiSettings.Parse(read)!;
        Assert.Equal((2, true, false), (dpi.CurrentStage, dpi.RippleControl, dpi.AngleSnap));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, dpi.ActiveStages);
        Assert.Equal(new[] { 800, 1600, 2400, 3200, 5000, 18000 }, dpi.ActiveStages.Select(dpi.Dpi));

        byte[] written = dpi.WithDpi(3, 2600).ToReport();
        OnlyChanged(read, written, must: [10], may: [50, 51]);
        Assert.Equal(2600, X11DpiSettings.Parse(written)!.Dpi(3));

        // Down from the doubled range: both flags of that stage go.
        written = dpi.WithDpi(6, 9000).ToReport();
        OnlyChanged(read, written, must: [6, 7], may: [13, 50, 51]);
        Assert.Equal((9000, 0, 0), (X11DpiSettings.Parse(written)!.Dpi(6), written[6] & 0x20, written[7] & 0x20));

        // A stage's colour and how a DPI change shows: only their own bytes.
        written = dpi.WithColour(2, 0x9B, 0x30, 0xFF).WithIndicator(1).ToReport();
        OnlyChanged(read, written, must: [28, 29, 30, 49], may: [50, 51]);
        Assert.Equal(((byte)0x9B, (byte)0x30, (byte)0xFF), X11DpiSettings.Parse(written)!.Colour(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => dpi.WithIndicator(4));

        written = dpi.WithCurrentStage(5).WithAngleSnap(true).ToReport();
        OnlyChanged(read, written, must: [3, 24], may: [50, 51]);
        Assert.Throws<ArgumentOutOfRangeException>(() => dpi.WithCurrentStage(7));

        // A broken checksum is no reading at all.
        read[50] ^= 0xFF;
        Assert.Null(X11DpiSettings.Parse(read));
    }

    [Fact]
    public void LightPowerAndKeyResponseShareOneReport()
    {
        byte[] read = LightingRead();
        var light = X11LightingSettings.Parse(read)!;
        Assert.Equal((X11LightMode.Static, 3, 8), (light.Mode, light.Speed, light.Brightness));
        Assert.Equal(((byte)0, (byte)0xFF, (byte)0), light.Colour);
        Assert.Equal((0.5, 10, 8), (light.SleepMinutes, light.DeepSleepMinutes, light.KeyResponseMs));

        var changed = X11LightingSettings.Parse(light.WithDeepSleepMinutes(45).WithKeyResponseMs(13).WithSleepMinutes(2.5).ToReport())!;
        Assert.Equal((45, 12, 2.5), (changed.DeepSleepMinutes, changed.KeyResponseMs, changed.SleepMinutes));
        Assert.Equal((3, 8, X11LightMode.Static), (changed.Speed, changed.Brightness, changed.Mode));

        byte[] colour = light.WithColour(0x9B, 0x30, 0xFF).ToReport();
        OnlyChanged(read, colour, must: [6, 7, 8], may: [11, 12]);
    }

    [Fact]
    public void ThePollingRateCarriesItsComplement()
    {
        var polling = X11PollingSettings.Parse(PollingRead())!;
        Assert.Equal(1000, polling.Rate);
        byte[] written = polling.WithRate(500).ToReport();
        Assert.Equal(new byte[] { 0x02, 0xFD }, written[3..5]);
        Assert.Equal(500, X11PollingSettings.Parse(written)!.Rate);
        Assert.Throws<ArgumentOutOfRangeException>(() => polling.WithRate(2000));
        Assert.Null(X11PollingSettings.Parse([0x06, 0x09, 0x01, 0x01, 0x00, 0, 0, 0, 0]));
    }

    [Fact]
    public void ButtonsAreReadInTheFirmwaresOrderAndWrittenInTheirOwn()
    {
        var buttons = X11ButtonSettings.ParseRead(ButtonsRead())!;
        Assert.True(X11ButtonSettings.IsReordered(ButtonsRead()));
        Assert.False(X11ButtonSettings.IsReordered(ButtonsReadInOrder()));
        // The documented default write: left, right, middle, off, off, DPI, forward, back, eight off, scroll up and down.
        byte[] expected = [0x08, 0x3B, 0x01, 0x02, 0, 0, 0x03, 0, 0, 0x04, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x0D, 0, 0, 0x06, 0, 0, 0x05, 0, 0,
            0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x01, 0, 0, 0x09, 0, 0, 0x0A, 0, 0, 0x00, 0x3E];
        Assert.Equal(expected, buttons.ToReport());
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Forward), buttons[7]);
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Back), buttons[8]);

        var closeWindow = new X11ButtonAction(X11ButtonAction.Shortcut, 0x04, 0x3D);
        byte[] written = buttons.With(8, closeWindow).ToReport();
        OnlyChanged(expected, written, must: [24, 25, 26], may: [57, 58]);
        Assert.Throws<ArgumentOutOfRangeException>(() => buttons.With(X11ButtonSettings.LeftSlot, new X11ButtonAction(X11ButtonAction.Right)));
        Assert.Throws<ArgumentOutOfRangeException>(() => buttons.With(7, new X11ButtonAction(X11ButtonAction.ModeKey)));

        // Firmware that keeps the written order: the read is the written report as it is.
        Assert.Equal(expected, X11ButtonSettings.ParseRead(ButtonsReadInOrder())!.ToReport());
    }

    [Fact]
    public void EventsAreBatteryConfirmationsAndStages()
    {
        Assert.Equal(new X11Event(X11EventKind.Battery, 0x01, 69), X11Protocol.ParseEvent([0x03, 0x55, 0x40, 0x01, 0x45]));
        Assert.Equal(new X11Event(X11EventKind.Acknowledgment, 0x00, 0x06), X11Protocol.ParseEvent([0x03, 0x55, 0x50, 0x00, 0x06]));
        Assert.Equal(new X11Event(X11EventKind.DpiStage, 0x04, 0x00), X11Protocol.ParseEvent([0x03, 0x55, 0x10, 0x04, 0x00]));
        Assert.Equal(X11EventKind.Other, X11Protocol.ParseEvent([0x03, 0x55, 0x80, 0x02, 0x00]).Kind);
        Assert.Equal(X11EventKind.None, X11Protocol.ParseEvent([0x02, 0xE9, 0x00]).Kind);
        Assert.Equal(1, X11Protocol.ParseProfile(ProfileRead()));
        Assert.Equal(1, X11Protocol.ParseProfile([0x0C, 0x0A, 0x03, 0x00, 0x05, 0x00]));
    }

    [Fact]
    public void TheFirmwareReportIsNeverSentNorRead()
    {
        Assert.DoesNotContain((byte)0x10, (IReadOnlySet<byte>)X11Protocol.Sendable);
        Assert.DoesNotContain((byte)0x10, (IReadOnlySet<byte>)X11Protocol.Readable);
        Assert.Throws<ArgumentOutOfRangeException>(() => X11Protocol.ReadGrantRequest(0x10, 0x01));
        Assert.Equal(new byte[] { 0xA0, 0x04, 0x38, 0x00, 0x01, 0x00, 0x00, 0x00 }, X11Protocol.ReadGrantRequest(0x04, 0x01));
    }

    internal static int[] Differences(byte[] a, byte[] b) =>
        Enumerable.Range(0, Math.Max(a.Length, b.Length)).Where(i => i >= a.Length || i >= b.Length || a[i] != b[i]).ToArray();

    /// <summary>The bytes in <paramref name="must"/> changed; besides them only the checksum bytes in <paramref name="may"/>.</summary>
    internal static void OnlyChanged(byte[] before, byte[] after, int[] must, int[] may)
    {
        var changed = Differences(before, after);
        Assert.All(must, i => Assert.Contains(i, changed));
        Assert.All(changed, i => Assert.True(must.Contains(i) || may.Contains(i), $"byte {i} changed"));
    }
}
