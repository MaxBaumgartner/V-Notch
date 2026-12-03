using System.Buffers.Binary;
using VNotch.Services.Peripherals;
using Xunit;

namespace VNotch.Tests;

/// <summary>
/// A mouse on the desk as far as V-Notch can tell: reads need a grant each, writes wait for the mouse's confirmation
/// and start from what it last returned, and nothing is written that the user did not change.
/// </summary>
public sealed class X11MouseTests
{
    private static X11Mouse Mouse(FakeX11Link link) => new(() => link, _ => Task.CompletedTask);

    [Fact]
    public async Task EverySettingIsReadThroughItsOwnGrant()
    {
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();

        var state = mouse.State;
        Assert.True(state.Found && state.Answering && state.CanWrite && !state.Wired);
        Assert.Equal((2, 18000), (state.Dpi!.CurrentStage, state.Dpi.Dpi(6)));
        Assert.Equal((X11LightMode.Static, 8, 1000), (state.Lighting!.Mode, state.Lighting.Brightness, state.Polling!.Rate));
        Assert.Equal(X11ButtonAction.Forward, state.Buttons![7].Action);
        Assert.True(state.ButtonsEditable);
        // Only grants went out, one before each report read.
        Assert.All(link.Sent, report => Assert.Equal(X11Protocol.ReadGrantReport, report[0]));
        Assert.Equal(new byte[] { 0x0C, 0x04, 0x06, 0x05, 0x08 }, link.Sent.Select(r => r[1]));
    }

    [Fact]
    public async Task TheFaceReadsOnlyWhatItShowsAndOnlyOnce()
    {
        // Every read holds up the mouse's movement for a moment over the radio: none that is not needed.
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.LoadAsync(X11Parts.Face);
        Assert.Equal(new byte[] { 0x0C, 0x04, 0x06 }, link.Sent.Select(r => r[1]));
        Assert.Null(mouse.State.Lighting);
        Assert.NotNull(mouse.State.Dpi);

        link.Sent.Clear();
        await mouse.LoadAsync(X11Parts.Face);
        await mouse.CloseAsync();
        await mouse.LoadAsync(X11Parts.Face);
        Assert.Empty(link.Sent);

        await mouse.LoadAsync(X11Parts.Face | X11Parts.Buttons);
        Assert.Equal(new byte[] { 0x08 }, link.Sent.Select(r => r[1]));
    }

    [Fact]
    public async Task AChangeReadsItsReportAgainOnlyWhenTheBytesAreOld()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var link = new FakeX11Link();
        using var mouse = new X11Mouse(() => link, _ => Task.CompletedTask, () => now);
        await mouse.LoadAsync(X11Parts.Face);
        link.Sent.Clear();

        Assert.True(await mouse.SetPollingRateAsync(500));
        Assert.Equal(new byte[] { X11Protocol.PollingReport }, link.Sent.Select(r => r[0]));

        // Later (the official app may have changed it meanwhile): that one report is read first, then changed.
        now = now.AddMinutes(3);
        link.Sent.Clear();
        Assert.True(await mouse.SetPollingRateAsync(250));
        Assert.Equal(new byte[] { X11Protocol.ReadGrantReport, X11Protocol.PollingReport }, link.Sent.Select(r => r[0]));
        Assert.Equal(X11Protocol.PollingReport, link.Sent[0][1]);
        Assert.Equal(250, mouse.State.Polling!.Rate);

        // A part never read is read before its first change.
        link.Sent.Clear();
        Assert.True(await mouse.SetBrightnessAsync(3));
        Assert.Equal(new byte[] { X11Protocol.ReadGrantReport, X11Protocol.LightingReport }, link.Sent.Select(r => r[0]));
    }

    [Fact]
    public async Task AChangeStartsFromTheMousesOwnBytesAndWaitsForItsConfirmation()
    {
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();
        link.Sent.Clear();

        Assert.True(await mouse.SetDpiAsync(6, 16000));
        byte[] written = Assert.Single(link.Sent);
        X11ProtocolTests.OnlyChanged(X11ProtocolTests.DpiRead(), written, must: [13], may: [6, 7, 21, 50, 51]);
        Assert.Equal(16000, mouse.State.Dpi!.Dpi(6));
        Assert.Null(mouse.State.Problem);

        Assert.True(await mouse.SelectStageAsync(4));
        Assert.True(await mouse.SetPollingRateAsync(500));
        Assert.True(await mouse.SetBrightnessAsync(5));
        Assert.Equal((4, 500, 5), (mouse.State.Dpi.CurrentStage, mouse.State.Polling!.Rate, mouse.State.Lighting!.Brightness));
        Assert.All(link.Sent, report => Assert.Contains(report[0], (IReadOnlySet<byte>)X11Protocol.Sendable));
    }

    [Fact]
    public async Task ARefusalOrSilenceLeavesTheMouseAsItWas()
    {
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();
        link.Sent.Clear();

        link.Refuse = X11Protocol.PollingReport;
        Assert.False(await mouse.SetPollingRateAsync(500));
        Assert.Single(link.Sent);
        Assert.Equal(1000, mouse.State.Polling!.Rate);
        Assert.Equal(X11Problem.NotConfirmed, mouse.State.Problem);

        // No confirmation at all: one more try, then given up.
        link.Refuse = null;
        link.Silent = true;
        link.Sent.Clear();
        Assert.False(await mouse.SetLightModeAsync(X11LightMode.Off));
        Assert.Equal(2, link.Sent.Count);
        Assert.Equal(X11LightMode.Static, mouse.State.Lighting!.Mode);
    }

    [Fact]
    public async Task ASleepingMouseOrOneOnTheCableIsNotWrittenTo()
    {
        var asleep = new FakeX11Link { Asleep = true };
        using (var mouse = Mouse(asleep))
        {
            await mouse.RefreshAsync();
            Assert.True(mouse.State.Found);
            Assert.False(mouse.State.Answering || mouse.State.CanWrite);
            Assert.False(await mouse.SetDpiAsync(1, 400));
            Assert.All(asleep.Sent, report => Assert.Equal(X11Protocol.ReadGrantReport, report[0]));
        }

        var wired = new FakeX11Link { Wired = true };
        using (var mouse = Mouse(wired))
        {
            await mouse.RefreshAsync();
            Assert.True(mouse.State.Answering);
            Assert.False(mouse.State.CanWrite);
            Assert.False(await mouse.SetPollingRateAsync(250));
            Assert.All(wired.Sent, report => Assert.Equal(X11Protocol.ReadGrantReport, report[0]));
        }

        using (var none = new X11Mouse(() => null, _ => Task.CompletedTask))
        {
            await none.RefreshAsync();
            Assert.False(none.State.Found);
        }
    }

    [Fact]
    public async Task AButtonChangeIsCheckedByReadingItBack()
    {
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();

        var closeWindow = new X11ButtonAction(X11ButtonAction.Shortcut, 0x04, 0x3D);
        Assert.True(await mouse.SetButtonAsync(8, closeWindow));
        Assert.Equal(closeWindow, mouse.State.Buttons![8]);
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Forward), mouse.State.Buttons[7]);
        Assert.False(await mouse.SetButtonAsync(X11ButtonSettings.LeftSlot, new X11ButtonAction(X11ButtonAction.Right)));

        // A firmware that keeps its slots elsewhere than its read shows: the read-back differs, and buttons are only
        // shown from then on.
        link.ScrambleButtons = true;
        Assert.False(await mouse.SetButtonAsync(7, new X11ButtonAction(X11ButtonAction.PlayPause)));
        Assert.False(mouse.State.ButtonsEditable);
        Assert.Equal(X11Problem.ButtonsDiffer, mouse.State.Problem);
        link.Sent.Clear();
        Assert.False(await mouse.SetButtonAsync(7, new X11ButtonAction(X11ButtonAction.Forward)));
        Assert.Empty(link.Sent);
    }

    [Fact]
    public async Task FirmwareThatReordersItsSlotsIsWrittenInItsOwnOrder()
    {
        var link = new FakeX11Link(reordered: true);
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Forward), mouse.State.Buttons![7]);

        var playPause = new X11ButtonAction(X11ButtonAction.PlayPause);
        Assert.True(await mouse.SetButtonAsync(7, playPause));
        Assert.Equal(playPause, mouse.State.Buttons![7]);
        Assert.True(mouse.State.ButtonsEditable);
        // Written in the taking order: slot 7 at bytes 21..23.
        byte[] written = link.Sent.Last(r => r[0] == X11Protocol.ButtonsReport);
        Assert.Equal(X11ButtonAction.PlayPause, written[21]);
    }

    [Fact]
    public async Task AnAnswerForAnotherReportIsAskedForAgain()
    {
        var link = new FakeX11Link { StaleReplies = 2 };
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();
        Assert.True(mouse.State.Answering);
        Assert.Equal(1000, mouse.State.Polling!.Rate);
    }

    [Fact]
    public async Task ListeningOpensTheReceiverWithoutSendingAndFindsItAgain()
    {
        var first = new FakeX11Link();
        var second = new FakeX11Link();
        var links = new Queue<FakeX11Link>([first, second]);
        using var mouse = new X11Mouse(() => links.Count > 0 ? links.Dequeue() : null, _ => Task.CompletedTask);
        var reports = new List<(int, byte)>();
        mouse.BatteryReported += (percent, status) => reports.Add((percent, status));

        await mouse.ListenAsync();
        Assert.True(mouse.State.Found);
        Assert.Empty(first.Sent);
        first.Raise(0x03, 0x55, 0x40, 0x01, 42);
        Assert.Equal(new[] { (42, (byte)0x01) }, reports);

        // Unplugged and back: the dead link is let go and the receiver opened again.
        await mouse.ListenAsync();
        Assert.Single(links);
        first.Alive = false;
        await mouse.ListenAsync();
        Assert.Empty(links);
        second.Raise(0x03, 0x55, 0x40, 0x03, 43);
        Assert.Equal((43, (byte)0x03), reports[^1]);
        Assert.Empty(second.Sent);
    }

    [Fact]
    public async Task TheMouseTellsItsBatteryAndStageOnItsOwn()
    {
        var link = new FakeX11Link();
        using var mouse = Mouse(link);
        await mouse.RefreshAsync();
        int changes = 0;
        mouse.Changed += () => changes++;

        link.Raise(0x03, 0x55, 0x40, 0x03, 87);
        Assert.Equal((87, true), (mouse.State.Battery, mouse.State.Charging));
        link.Raise(0x03, 0x55, 0x40, 0x01, 86);
        Assert.Equal((86, false), (mouse.State.Battery, mouse.State.Charging));
        link.Raise(0x03, 0x55, 0x10, 0x04, 0x00);
        Assert.Equal(4, mouse.State.Dpi!.CurrentStage);
        Assert.Equal(3, changes);
    }
}

/// <summary>
/// Answers like an X11 behind its receiver: a read needs a grant first (else garbage), a write is confirmed on the
/// events channel, and buttons come back in the firmware's read order. Asleep, it answers nothing.
/// </summary>
internal sealed class FakeX11Link : IX11Link
{
    private readonly Dictionary<byte, byte[]> _reports;
    private readonly bool _reordered;
    private byte? _granted;
    private byte[] _last = [];
    private int _stale;

    /// <param name="reordered">Firmware that hands buttons back reordered (as documented) instead of as taken.</param>
    public FakeX11Link(bool reordered = false)
    {
        _reordered = reordered;
        _reports = new()
        {
            [X11Protocol.ProfileReport] = X11ProtocolTests.ProfileRead(),
            [X11Protocol.DpiReport] = X11ProtocolTests.DpiRead(),
            [X11Protocol.LightingReport] = X11ProtocolTests.LightingRead(),
            [X11Protocol.PollingReport] = X11ProtocolTests.PollingRead(),
            [X11Protocol.ButtonsReport] = reordered ? X11ProtocolTests.ButtonsRead() : X11ProtocolTests.ButtonsReadInOrder()
        };
    }

    /// <summary>How many times each report read first returns the receiver's previous answer.</summary>
    public int StaleReplies { get; init; }

    public bool Wired { get; init; }
    public bool Alive { get; set; } = true;
    public bool Asleep { get; set; }
    public bool Silent { get; set; }
    public byte? Refuse { get; set; }
    public bool ScrambleButtons { get; set; }
    public List<byte[]> Sent { get; } = [];
    public event Action<byte[]>? Received;

    public bool Send(byte[] report)
    {
        Assert.Contains(report[0], (IReadOnlySet<byte>)X11Protocol.Sendable);
        Sent.Add(report.ToArray());
        if (report[0] == X11Protocol.ReadGrantReport)
        {
            _granted = Asleep ? null : report[1];
            return true;
        }
        if (Asleep || Silent) return true;
        bool accepted = Refuse != report[0];
        if (accepted) _reports[report[0]] = report[0] == X11Protocol.ButtonsReport ? ReadOrder(report) : report.ToArray();
        Raise(0x03, 0x55, 0x50, (byte)(accepted ? 0 : 1), report[0]);
        return true;
    }

    public byte[]? Get(byte reportId)
    {
        if (Asleep) return null;
        var buffer = new byte[X11Protocol.ReportLength(reportId)];
        buffer[0] = reportId;
        if (reportId == X11Protocol.ReadGrantReport)
        {
            buffer[1] = (byte)(_granted != null ? 1 : 0);
            _stale = StaleReplies;
            return _last = buffer;
        }
        if (_granted == null) return buffer;
        // The mouse's reply still on its way over the radio: the receiver hands back what it had.
        if (_stale-- > 0) return _last[..Math.Min(_last.Length, buffer.Length)];
        _granted = null;
        _reports[reportId].CopyTo(buffer, 0);
        return _last = buffer;
    }

    public void Raise(params byte[] message) => Received?.Invoke(message);

    /// <summary>
    /// The read-back: as taken, or on reordering firmware written 7 in 5, 8 in 6, 6 in 8, 17 and 18 swapped and the
    /// mode key in 7. Scrambled, the two side buttons come back swapped, an order V-Notch does not know.
    /// </summary>
    private byte[] ReadOrder(byte[] written)
    {
        int[] asTaken = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
        int[] reordered = [0, 1, 2, 3, 4, 7, 8, -1, 6, 9, 10, 11, 12, 13, 14, 15, 16, 18, 17];
        int[] swapped = [0, 1, 2, 3, 4, 5, 6, 8, 7, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
        int[] fromWritten = ScrambleButtons ? swapped : _reordered ? reordered : asTaken;
        var read = written.ToArray();
        for (int slot = 1; slot <= 18; slot++)
        {
            int from = fromWritten[slot];
            var target = read.AsSpan(3 + (slot - 1) * 3, 3);
            if (from < 0) { target[0] = X11ButtonAction.ModeKey; target[1] = target[2] = 0; continue; }
            written.AsSpan(3 + (from - 1) * 3, 3).CopyTo(target);
        }
        BinaryPrimitives.WriteUInt16BigEndian(read.AsSpan(57), (ushort)X11Protocol.Sum(read.AsSpan(3, 54)));
        return read;
    }

    public void Dispose() { }
}
