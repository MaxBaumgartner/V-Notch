using System.ComponentModel;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace VNotch.Services.Peripherals;

/// <summary>The wire to the mouse: feature reports out and in, event reports as they come.</summary>
internal interface IX11Link : IDisposable
{
    /// <summary>On the cable instead of the 2.4 GHz receiver (another product ID; V-Notch then only reads).</summary>
    bool Wired { get; }
    /// <summary>Still reading the mouse's own reports (false once the receiver is gone).</summary>
    bool Alive { get; }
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
    private volatile bool _eventsEnded;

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
    public bool Alive => _events != null && !_eventsEnded;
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
                _eventsEnded = true;
                return;
            }
            if (read <= 0)
            {
                _eventsEnded = true;
                return;
            }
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

/// <summary>The settings in groups, one report each: the face needs only DPI and the polling rate.</summary>
[Flags]
internal enum X11Parts
{
    None = 0,
    Dpi = 1,
    Polling = 2,
    Lighting = 4,
    Buttons = 8,
    Face = Dpi | Polling,
    All = Dpi | Polling | Lighting | Buttons
}

/// <summary>
/// One mouse: reads its settings and changes one thing at a time as the user asks. Every change starts from the bytes
/// the mouse last returned and alters only the asked-for field, so settings V-Notch does not know stay as they are.
/// Nothing is ever sent on its own: no defaults, no profile switches, no firmware reports.
/// Every read goes over the radio and holds up the mouse's movement for a moment, so each report is read once, when
/// it is first needed, with a pause between reports; it is read again only before a change, if older than a while.
/// </summary>
internal sealed class X11Mouse : IDisposable
{
    private static readonly TimeSpan GrantDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StaleReplyDelay = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan ReadGap = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);
    private const int ReadAttempts = 4;
    private const string LogTag = "MOUSE";

    private readonly Func<IX11Link?> _open;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<X11Parts, DateTime> _readAt = [];
    private int? _profile;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private IX11Link? _link;
    private TaskCompletionSource<bool>? _ack;
    private byte _ackReport;
    private X11State _state = X11State.Unknown;
    private bool _disposed;

    public X11Mouse(Func<IX11Link?>? open = null, Func<TimeSpan, Task>? delay = null, Func<DateTime>? now = null)
    {
        _open = open ?? X11HidLink.Open;
        _delay = delay ?? (wait => Task.Delay(wait));
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>Raised on a background thread after <see cref="State"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Raised on a background thread for each battery report: percent and status (1 battery, 2 full, 3 charging).</summary>
    public event Action<int, byte>? BatteryReported;

    /// <summary>
    /// Keeps the receiver open to hear the mouse's own reports (battery, DPI stage) while the tab is out of sight:
    /// opens it when it is not open (or was unplugged), and sends nothing.
    /// </summary>
    public Task ListenAsync() => RunAsync(() =>
    {
        if (_link is { Alive: false }) CloseLink();
        var link = EnsureLink();
        if (link == null)
        {
            if (State.Found)
            {
                _readAt.Clear();
                _profile = null;
                Update(_ => X11State.Unknown);
            }
            return Task.FromResult(false);
        }
        if (!State.Found || State.Wired != link.Wired) Update(s => s with { Found = true, Wired = link.Wired });
        return Task.FromResult(true);
    }, false);

    public X11State State
    {
        get { lock (_sync) return _state; }
    }

    /// <summary>Reads every setting again (opening the receiver when needed).</summary>
    public Task RefreshAsync() => LoadAsync(X11Parts.All, again: true);

    /// <summary>
    /// Reads the asked-for parts that were not read yet (all of them with <paramref name="again"/>). When the first
    /// gets no answer the rest are not tried: the mouse sleeps, or the receiver is gone.
    /// </summary>
    public Task LoadAsync(X11Parts parts, bool again = false) => RunAsync(async () =>
    {
        var link = EnsureLink();
        if (link == null)
        {
            _readAt.Clear();
            _profile = null;
            Update(_ => X11State.Unknown);
            return true;
        }
        Update(s => s with { Found = true, Wired = link.Wired });
        var wanted = Enum.GetValues<X11Parts>().Where(p => p is X11Parts.Dpi or X11Parts.Polling or X11Parts.Lighting or X11Parts.Buttons
            && parts.HasFlag(p) && (again || !_readAt.ContainsKey(p))).ToList();
        if (wanted.Count == 0) return true;
        Update(s => s with { Loading = true });
        bool answered = false;
        foreach (var part in wanted)
        {
            if (part != wanted[0]) await _delay(ReadGap);
            bool read = await ReadPartAsync(link, part);
            answered |= read;
            if (!answered) break;
        }
        Update(s => s with { Loading = false, Answering = answered });
        // Nothing answered and the receiver gone: look it up again next time. A sleeping mouse keeps its receiver open,
        // so its battery reports are still heard.
        if (!answered && !link.Alive) CloseLink();
        return true;
    }, false);

    private async Task<bool> ReadPartAsync(IX11Link link, X11Parts part)
    {
        if (_profile == null)
        {
            byte[]? data = await ReadAsync(link, X11Protocol.ProfileReport, 0x00);
            if (data == null) return false;
            _profile = X11Protocol.ParseProfile(data);
            await _delay(ReadGap);
        }
        byte profile = (byte)_profile.Value;
        switch (part)
        {
            case X11Parts.Dpi:
                if (X11DpiSettings.Parse(await ReadAsync(link, X11Protocol.DpiReport, profile) ?? []) is not { } dpi) return false;
                Update(s => s with { Dpi = dpi, ProfileId = profile });
                break;
            case X11Parts.Polling:
                if (X11PollingSettings.Parse(await ReadAsync(link, X11Protocol.PollingReport, profile) ?? []) is not { } polling) return false;
                Update(s => s with { Polling = polling, ProfileId = profile });
                break;
            case X11Parts.Lighting:
                if (X11LightingSettings.Parse(await ReadAsync(link, X11Protocol.LightingReport, profile) ?? []) is not { } lighting) return false;
                Update(s => s with { Lighting = lighting, ProfileId = profile });
                break;
            case X11Parts.Buttons:
                if (X11ButtonSettings.ParseRead(await ReadAsync(link, X11Protocol.ButtonsReport, profile) ?? []) is not { } buttons) return false;
                Update(s => s with { Buttons = buttons, ProfileId = profile });
                break;
            default:
                return false;
        }
        _readAt[part] = _now();
        return true;
    }

    /// <summary>Before a change: the part as the mouse has it now, read again only when the last read is a while ago.</summary>
    private async Task<bool> EnsureFreshAsync(IX11Link link, X11Parts part) =>
        (_readAt.TryGetValue(part, out var at) && _now() - at < FreshFor) || await ReadPartAsync(link, part);

    public Task<bool> SelectStageAsync(int stage) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithCurrentStage(stage), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetDpiAsync(int stage, int dpi) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithDpi(stage, dpi), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetAngleSnapAsync(bool on) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithAngleSnap(on), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetRippleControlAsync(bool on) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithRippleControl(on), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetStageColourAsync(int stage, byte r, byte g, byte b) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithColour(stage, r, g, b), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetDpiIndicatorAsync(int indicator) => ChangeAsync(X11Parts.Dpi, s => s.Dpi, d => d.WithIndicator(indicator), d => d.ToReport(), (s, d) => s with { Dpi = d });
    public Task<bool> SetPollingRateAsync(int hz) => ChangeAsync(X11Parts.Polling, s => s.Polling, p => p.WithRate(hz), p => p.ToReport(), (s, p) => s with { Polling = p });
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
        if (!State.CanWrite || !State.ButtonsEditable || State.Buttons == null || slot == X11ButtonSettings.LeftSlot) return false;
        var link = EnsureLink();
        if (link == null || !await EnsureFreshAsync(link, X11Parts.Buttons) || State.Buttons is not { } current) return false;
        var state = State;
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
        _readAt[X11Parts.Buttons] = _now();
        return true;
    }, false);

    /// <summary>Lets go of the receiver (the tab is out of sight); the next refresh opens it again.</summary>
    public Task CloseAsync() => RunAsync(() =>
    {
        CloseLink();
        return Task.FromResult(true);
    }, false);

    private Task<bool> ChangeLighting(Func<X11LightingSettings, X11LightingSettings> change) =>
        ChangeAsync(X11Parts.Lighting, s => s.Lighting, change, l => l.ToReport(), (s, l) => s with { Lighting = l });

    private Task<bool> ChangeAsync<T>(X11Parts part, Func<X11State, T?> pick, Func<T, T> change, Func<T, byte[]> report,
        Func<X11State, T, X11State> store) where T : class => RunAsync(async () =>
    {
        if (!State.CanWrite) return false;
        var link = EnsureLink();
        if (link == null || !await EnsureFreshAsync(link, part) || pick(State) is not { } current) return false;
        T next;
        try { next = change(current); }
        catch (ArgumentOutOfRangeException) { return false; }
        bool confirmed = await WriteAsync(link, report(next));
        Update(s => confirmed ? store(s, next) with { Problem = null } : s with { Problem = X11Problem.NotConfirmed });
        if (confirmed) _readAt[part] = _now();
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
                BatteryReported?.Invoke(message.B, message.A);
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
            // A read that broke off is no read under way.
            Update(s => s.Loading ? s with { Loading = false } : s);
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
