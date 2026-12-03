using System.ComponentModel;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace VNotch.Services.Peripherals;

/// <summary>The wire to the mouse: feature reports out and in, event reports as they come.</summary>
internal interface IX11Link : IDisposable
{
    /// <summary>On the cable instead of the 2.4 GHz receiver (another product ID; V-Notch then only reads).</summary>
    bool Wired { get; }
    bool Send(byte[] report);
    byte[]? Get(byte reportId);
    event Action<byte[]>? Received;
}

/// <summary>The X11's receiver (or cable) through Windows' HID driver: the command and the events collection.</summary>
internal sealed class X11HidLink : IX11Link
{
    private readonly SafeFileHandle _command;
    private readonly int _featureLength;
    private readonly FileStream? _events;
    private readonly CancellationTokenSource _stop = new();

    private X11HidLink(SafeFileHandle command, HidCollectionInfo commandInfo, HidCollectionInfo? eventsInfo)
    {
        _command = command;
        _featureLength = commandInfo.FeatureLength;
        Wired = commandInfo.ProductId == X11Protocol.WiredProductId;
        if (eventsInfo == null) return;
        var handle = HidDevices.Open(eventsInfo.Path, forEvents: true);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return;
        }
        _events = HidDevices.InputStream(handle, eventsInfo.InputLength);
        _ = ReadEventsAsync(_events, eventsInfo.InputLength);
    }

    public bool Wired { get; }
    public event Action<byte[]>? Received;

    /// <summary>The first X11 found, or null when no receiver or cable is plugged in.</summary>
    public static X11HidLink? Open()
    {
        var found = HidDevices.Find(X11Protocol.VendorId, [X11Protocol.WirelessProductId, X11Protocol.WiredProductId]);
        var command = found.FirstOrDefault(c => c.UsagePage == X11Protocol.CommandUsagePage && c.FeatureLength > 0);
        if (command == null) return null;
        var events = found.FirstOrDefault(c => c.UsagePage == X11Protocol.EventsUsagePage && c.ProductId == command.ProductId && c.InputLength > 0);
        var handle = HidDevices.Open(command.Path, forEvents: false);
        if (!handle.IsInvalid) return new X11HidLink(handle, command, events);
        handle.Dispose();
        return null;
    }

    public bool Send(byte[] report)
    {
        if (report.Length == 0 || !X11Protocol.Sendable.Contains(report[0]))
            throw new InvalidOperationException($"Report 0x{(report.Length > 0 ? report[0] : 0):X2} is not one V-Notch sends.");
        return HidDevices.SetFeature(_command, report, _featureLength);
    }

    public byte[]? Get(byte reportId)
    {
        if (reportId != X11Protocol.ReadGrantReport && !X11Protocol.Readable.Contains(reportId))
            throw new InvalidOperationException($"Report 0x{reportId:X2} is not one V-Notch reads.");
        // The receiver stalls a GET_REPORT longer than the report (error 31): always the report's own length.
        return HidDevices.GetFeature(_command, reportId, X11Protocol.ReportLength(reportId));
    }

    private async Task ReadEventsAsync(FileStream stream, int length)
    {
        var buffer = new byte[length];
        while (!_stop.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, _stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return;
            }
            if (read <= 0) return;
            Received?.Invoke(buffer.AsSpan(0, read).ToArray());
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _events?.Dispose();
        _command.Dispose();
        _stop.Dispose();
    }
}

/// <summary>What V-Notch knows about the mouse; replaced as a whole whenever something changes.</summary>
internal sealed record X11State
{
    public static readonly X11State Unknown = new();

    /// <summary>The receiver (or cable) is plugged in.</summary>
    public bool Found { get; init; }
    public bool Wired { get; init; }
    /// <summary>The last read got answers: a sleeping mouse (or one switched off) cannot answer through its receiver.</summary>
    public bool Answering { get; init; }
    public bool Loading { get; init; }
    public int ProfileId { get; init; } = 1;
    public X11DpiSettings? Dpi { get; init; }
    public X11LightingSettings? Lighting { get; init; }
    public X11PollingSettings? Polling { get; init; }
    public X11ButtonSettings? Buttons { get; init; }
    /// <summary>False when this firmware lays the buttons out differently than expected: then they are only shown.</summary>
    public bool ButtonsEditable { get; init; } = true;
    public int? Battery { get; init; }
    public bool Charging { get; init; }
    /// <summary>The last change the mouse did not confirm, for a short note (null after a confirmed one).</summary>
    public X11Problem? Problem { get; init; }

    public bool CanWrite => Found && !Wired && Answering;
}

internal enum X11Problem { NotConfirmed, ButtonsDiffer }

/// <summary>
/// One mouse: reads its settings and changes one thing at a time as the user asks. Every change starts from the bytes
/// the mouse last returned and alters only the asked-for field, so settings V-Notch does not know stay as they are.
/// Nothing is ever sent on its own: no defaults, no profile switches, no firmware reports.
/// </summary>
internal sealed class X11Mouse : IDisposable
{
    private static readonly TimeSpan GrantDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StaleReplyDelay = TimeSpan.FromMilliseconds(30);
    private const int ReadAttempts = 4;
    private const string LogTag = "MOUSE";

    private readonly Func<IX11Link?> _open;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private IX11Link? _link;
    private TaskCompletionSource<bool>? _ack;
    private byte _ackReport;
    private X11State _state = X11State.Unknown;
    private bool _disposed;

    public X11Mouse(Func<IX11Link?>? open = null, Func<TimeSpan, Task>? delay = null)
    {
        _open = open ?? X11HidLink.Open;
        _delay = delay ?? (wait => Task.Delay(wait));
    }

    /// <summary>Raised on a background thread after <see cref="State"/> changed.</summary>
    public event Action? Changed;

    public X11State State
    {
        get { lock (_sync) return _state; }
    }

    /// <summary>Reads every setting again (opening the receiver when needed).</summary>
    public Task RefreshAsync() => RunAsync(async () =>
    {
        var link = EnsureLink();
        if (link == null)
        {
            Update(_ => X11State.Unknown);
            return true;
        }
        Update(s => s with { Found = true, Wired = link.Wired, Loading = true });
        int profile = X11Protocol.ParseProfile(await ReadAsync(link, X11Protocol.ProfileReport, 0x00) ?? []);
        var dpi = X11DpiSettings.Parse(await ReadAsync(link, X11Protocol.DpiReport, (byte)profile));
        var lighting = X11LightingSettings.Parse(await ReadAsync(link, X11Protocol.LightingReport, (byte)profile));
        var polling = X11PollingSettings.Parse(await ReadAsync(link, X11Protocol.PollingReport, (byte)profile));
        var buttons = X11ButtonSettings.ParseRead(await ReadAsync(link, X11Protocol.ButtonsReport, (byte)profile) ?? []);
        bool answering = dpi != null || lighting != null || polling != null || buttons != null;
        Update(s => s with
        {
            Loading = false,
            Answering = answering,
            ProfileId = profile,
            Dpi = dpi ?? s.Dpi,
            Lighting = lighting ?? s.Lighting,
            Polling = polling ?? s.Polling,
            Buttons = buttons ?? s.Buttons
        });
        // Nothing answered: the receiver may be gone or the mouse switched mode; look it up again next time.
        if (!answering) CloseLink();
        return true;
    }, false);

    public Task<bool> SelectStageAsync(int stage) => ChangeAsync(s => s.Dpi, d => d.WithCurrentStage(stage), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetDpiAsync(int stage, int dpi) => ChangeAsync(s => s.Dpi, d => d.WithDpi(stage, dpi), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetAngleSnapAsync(bool on) => ChangeAsync(s => s.Dpi, d => d.WithAngleSnap(on), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetRippleControlAsync(bool on) => ChangeAsync(s => s.Dpi, d => d.WithRippleControl(on), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetPollingRateAsync(int hz) => ChangeAsync(s => s.Polling, p => p.WithRate(hz), p => p.ToReport(), (s, p) => s with { Polling = p });
    public Task<bool> SetLightModeAsync(X11LightMode mode) => ChangeLighting(l => l.WithMode(mode));
    public Task<bool> SetLightColourAsync(byte r, byte g, byte b) => ChangeLighting(l => l.WithColour(r, g, b));
    public Task<bool> SetBrightnessAsync(int level) => ChangeLighting(l => l.WithBrightness(level));
    public Task<bool> SetLightSpeedAsync(int speed) => ChangeLighting(l => l.WithSpeed(speed));
    public Task<bool> SetSleepAsync(double minutes) => ChangeLighting(l => l.WithSleepMinutes(minutes));
    public Task<bool> SetDeepSleepAsync(int minutes) => ChangeLighting(l => l.WithDeepSleepMinutes(minutes));
    public Task<bool> SetKeyResponseAsync(int ms) => ChangeLighting(l => l.WithKeyResponseMs(ms));

    /// <summary>
    /// A new action for one button, then a read to check it landed where expected; if it did not, buttons are only
    /// shown from then on (another firmware may order them differently).
    /// </summary>
    public Task<bool> SetButtonAsync(int slot, X11ButtonAction action) => RunAsync(async () =>
    {
        var state = State;
        if (!state.CanWrite || !state.ButtonsEditable || state.Buttons is not { } current || slot == X11ButtonSettings.LeftSlot) return false;
        var link = EnsureLink();
        if (link == null) return false;
        X11ButtonSettings next;
        try { next = current.With(slot, action); }
        catch (ArgumentOutOfRangeException) { return false; }
        if (!await WriteAsync(link, next.ToReport()))
        {
            Update(s => s with { Problem = X11Problem.NotConfirmed });
            return false;
        }
        byte[]? readBack = await ReadAsync(link, X11Protocol.ButtonsReport, (byte)state.ProfileId);
        var read = X11ButtonSettings.ParseRead(readBack ?? []);
        if (read != null && !next.MatchesOnButtons(read))
        {
            RuntimeLog.Warn(LogTag, "Button mapping read back differently; button changes are off for this mouse.");
            Update(s => s with { Buttons = read, ButtonsEditable = false, Problem = X11Problem.ButtonsDiffer });
            return false;
        }
        Update(s => s with { Buttons = read ?? next, Problem = null });
        return true;
    }, false);

    /// <summary>Lets go of the receiver (the tab is out of sight); the next refresh opens it again.</summary>
    public Task CloseAsync() => RunAsync(() =>
    {
        CloseLink();
        return Task.FromResult(true);
    }, false);

    private Task<bool> ChangeLighting(Func<X11LightingSettings, X11LightingSettings> change) =>
        ChangeAsync(s => s.Lighting, change, l => l.ToReport(), (s, l) => s with { Lighting = l });

    private Task<bool> ChangeAsync<T>(Func<X11State, T?> pick, Func<T, T> change, Func<T, byte[]> report, Func<X11State, T, X11State> store)
        where T : class => RunAsync(async () =>
    {
        var state = State;
        if (!state.CanWrite || pick(state) is not { } current) return false;
        var link = EnsureLink();
        if (link == null) return false;
        T next;
        try { next = change(current); }
        catch (ArgumentOutOfRangeException) { return false; }
        bool confirmed = await WriteAsync(link, report(next));
        Update(s => confirmed ? store(s, next) with { Problem = null } : s with { Problem = X11Problem.NotConfirmed });
        return confirmed;
    }, false);

    /// <summary>
    /// One read: ask for the grant, check it was given, then fetch the report. The receiver answers a GET at once from
    /// what it holds, so an answer for another report (the mouse's reply still on its way) is asked for again.
    /// </summary>
    private async Task<byte[]?> ReadAsync(IX11Link link, byte report, byte parameter)
    {
        if (!await Task.Run(() => link.Send(X11Protocol.ReadGrantRequest(report, parameter)))) return null;
        await _delay(GrantDelay);
        byte[]? grant = await Task.Run(() => link.Get(X11Protocol.ReadGrantReport));
        if (grant == null || !X11Protocol.IsGranted(grant)) return null;
        for (int attempt = 0; attempt < ReadAttempts; attempt++)
        {
            byte[]? data = await Task.Run(() => link.Get(report));
            if (data == null) return null;
            if (data.Length > 0 && data[0] == report) return data.AsSpan(0, Math.Min(data.Length, X11Protocol.ReportLength(report))).ToArray();
            await _delay(StaleReplyDelay);
        }
        return null;
    }

    /// <summary>Sends a report and waits for the mouse to confirm it; one more try after a missed confirmation.</summary>
    private async Task<bool> WriteAsync(IX11Link link, byte[] report)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _ack = ack;
                _ackReport = report[0];
            }
            bool sent = await Task.Run(() => link.Send(report));
            if (!sent)
            {
                ClearAck(ack);
                return false;
            }
            var done = await Task.WhenAny(ack.Task, _delay(AckTimeout));
            ClearAck(ack);
            // A refusal is final; only silence is worth a second try.
            if (done == ack.Task) return await ack.Task;
        }
        return false;
    }

    private void ClearAck(TaskCompletionSource<bool> ack)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_ack, ack)) _ack = null;
        }
    }

    private void OnReceived(byte[] data)
    {
        var message = X11Protocol.ParseEvent(data);
        switch (message.Kind)
        {
            case X11EventKind.Acknowledgment:
                TaskCompletionSource<bool>? ack;
                lock (_sync) ack = _ack != null && _ackReport == message.B ? _ack : null;
                ack?.TrySetResult(message.A == 0);
                break;
            case X11EventKind.Battery when message.B <= 100:
                Update(s => s with { Battery = message.B, Charging = message.A == 0x03 });
                break;
            case X11EventKind.DpiStage:
                Update(s => s.Dpi is { } dpi && dpi.ActiveStages.Contains(message.A) ? s with { Dpi = dpi.WithCurrentStage(message.A) } : s);
                break;
        }
    }

    private IX11Link? EnsureLink()
    {
        if (_link != null) return _link;
        _link = _open();
        if (_link != null) _link.Received += OnReceived;
        return _link;
    }

    private void CloseLink()
    {
        if (_link == null) return;
        _link.Received -= OnReceived;
        _link.Dispose();
        _link = null;
    }

    private void Update(Func<X11State, X11State> change)
    {
        lock (_sync) _state = change(_state);
        Changed?.Invoke();
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> work, T failed)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return failed;
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or Win32Exception)
        {
            RuntimeLog.Warn(LogTag, $"Mouse call failed: {ex.Message}");
            CloseLink();
            return failed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync) _ack?.TrySetResult(false);
        CloseLink();
    }
}
