using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using VNotch.Interop;
using VNotch.Models;
using VNotch.Services;
using static VNotch.Services.Win32Interop;

namespace VNotch.Controllers;

public interface ISpotlightController : IDisposable
{
    bool IsHotkeyRegistered { get; }
    void Initialize(Window host, NotchSettings settings);
    void ApplySettings(NotchSettings settings);

    /// <summary>A fullscreen app has hidden the notch, or no longer does.</summary>
    void SetFullscreenAppInFront(bool inFront) { }
}

internal sealed partial class SpotlightController : ISpotlightController, IAsyncDisposable
{
    private const string LogTag = "SPOTLIGHT-HOTKEY";
    private const int HotkeyId = 0x564E;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly Func<SpotlightWindow> _windowFactory;
    private SpotlightWindow? _window;
    private Window? _host;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private DedicatedKeyboardHook? _keyboardHook;
    private StartMenuHooks? _startHooks;
    // Set only while a Win tap toggles Spotlight: that opening brings an auto-hidden taskbar up too.
    private bool _winTapToggle;
    private long _pressedAt;
    private readonly SpotlightKeyboardState _keyboardState = new();
    private bool _nativeRegistered;
    private NotchSettings? _settings;
    private bool _disposed;
    private int _hostGeneration;

    public bool IsHotkeyRegistered => _nativeRegistered || _keyboardHook?.IsInstalled == true;

    public SpotlightController(Func<SpotlightWindow> windowFactory)
    {
        _windowFactory = windowFactory;
    }

    public void Initialize(Window host, NotchSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host == host) return;
        DetachHost();

        _host = host;
        host.Closed += Host_Closed;
        _hwnd = new WindowInteropHelper(host).EnsureHandle();
        if (_hwnd != IntPtr.Zero)
        {
            _source = HwndSource.FromHwnd(_hwnd);
            _source?.AddHook(WndProc);
        }
        ApplySettings(settings);
    }

    public void ApplySettings(NotchSettings settings)
    {
        if (_disposed) return;

        bool spotlightChanged = _settings == null || _settings.EnableSpotlight != settings.EnableSpotlight;
        bool historyChanged = _settings == null || _settings.EnableSpotlightHistory != settings.EnableSpotlightHistory;
        bool languageChanged = _settings == null || !string.Equals(_settings.Language, settings.Language, StringComparison.Ordinal);
        bool glassChanged = _settings == null
            || !string.Equals(_settings.NotchStyle, settings.NotchStyle, StringComparison.OrdinalIgnoreCase)
            || !(_settings.LiquidGlass?.ValueEquals(settings.LiquidGlass) ?? (settings.LiquidGlass == null));

        bool aiChanged = HasAiConfigChanged(_settings, settings);

        _settings = settings.Clone();
        if (glassChanged || historyChanged || languageChanged || aiChanged)
        {
            _window?.ApplySettings(_settings);
        }

        if (_hwnd == IntPtr.Zero) return;
        UpdateStartReplacement();

        if (spotlightChanged || (!IsHotkeyRegistered && settings.EnableSpotlight))
        {
            DisableHotkey();

            if (!settings.EnableSpotlight)
            {
                _window?.HideSpotlight();
                return;
            }

            _nativeRegistered = RegisterHotKey(_hwnd, HotkeyId, MOD_ALT | MOD_NOREPEAT, VK_SPACE);
            if (_nativeRegistered)
            {
                RuntimeLog.Log(LogTag, "Alt+Space registered with Windows");
                UpdateKeyboardHook();
                return;
            }

            int error = Marshal.GetLastWin32Error();
            if (error == ErrorHotkeyAlreadyRegistered && EnsureKeyboardHook())
            {
                RuntimeLog.Warn(LogTag,
                    "Alt+Space is owned by another app; keyboard fallback enabled");
                return;
            }

            RuntimeLog.Warn(LogTag,
                $"Could not enable Alt+Space (Win32={error})");
        }
    }

    private static bool HasAiConfigChanged(NotchSettings? previous, NotchSettings current)
    {
        if (previous == null
            || previous.SpotlightDefaultAi != current.SpotlightDefaultAi
            || previous.SpotlightAiWordsPerSecond != current.SpotlightAiWordsPerSecond
            || !string.Equals(previous.SpotlightAiProvider, current.SpotlightAiProvider, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (string provider in VNotch.Services.Spotlight.SpotlightAiService.Providers)
        {
            if (VNotch.Services.Spotlight.SpotlightAiService.Configuration(previous, provider)
                != VNotch.Services.Spotlight.SpotlightAiService.Configuration(current, provider))
            {
                return true;
            }
        }
        return false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt64() == HotkeyId)
        {
            handled = true;
            // Leave the native message callback before activation/layout work.
            int generation = _hostGeneration;
            _source?.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Input, (Action)(() =>
                {
                    if (generation == _hostGeneration) ToggleSpotlight();
                }));
        }
        return IntPtr.Zero;
    }

    internal static bool IsAltSpaceKey(uint vkCode, uint flags)
    {
        vn_spotlight_is_alt_space_key(vkCode, flags, out byte match);
        return match != 0;
    }

    internal static bool IsEscapeKey(uint vkCode)
    {
        vn_spotlight_is_escape_key(vkCode, out byte match);
        return match != 0;
    }

    internal static bool ShouldDispatchFallbackToggle(
        bool spaceIsAlreadyDown,
        uint lastSpaceEventTime,
        uint currentTime)
    {
        vn_spotlight_should_dispatch_fallback_toggle(
            spaceIsAlreadyDown ? (byte)1 : (byte)0,
            lastSpaceEventTime,
            currentTime,
            out byte dispatch);
        return dispatch != 0;
    }

    [LibraryImport(NativeAbi.LibraryName)]
    private static partial int vn_spotlight_is_alt_space_key(uint vk_code, uint flags, out byte out_match);

    [LibraryImport(NativeAbi.LibraryName)]
    private static partial int vn_spotlight_is_escape_key(uint vk_code, out byte out_match);

    [LibraryImport(NativeAbi.LibraryName)]
    private static partial int vn_spotlight_should_dispatch_fallback_toggle(
        byte space_already_down, uint last_space_time, uint current_time, out byte out_dispatch);

    private bool EnsureKeyboardHook()
    {
        _keyboardState.Configure(true, !_nativeRegistered, _window?.IsSpotlightOpen == true);
        if (_keyboardHook?.IsInstalled == true) return true;
        _keyboardHook?.Dispose();
        var dispatcher = _host?.Dispatcher;
        if (dispatcher == null) return false;
        int generation = _hostGeneration;
        _keyboardHook = new DedicatedKeyboardHook((key, message) =>
        {
            var action = _keyboardState.Process(key, message);
            if (action is SpotlightKeyboardAction.Toggle or SpotlightKeyboardAction.Escape)
            {
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, (Action)(() =>
                {
                    if (_disposed || generation != _hostGeneration) return;
                    if (action == SpotlightKeyboardAction.Toggle) ToggleSpotlight();
                    else if (_window?.IsSpotlightOpen == true) _window.HandleGlobalEscape();
                }));
            }
            return action != SpotlightKeyboardAction.None;
        });
        if (_keyboardHook.IsInstalled) return true;
        RuntimeLog.Warn(LogTag,
            $"Could not install keyboard hook (Win32={_keyboardHook.InstallationError})");
        _keyboardHook.Dispose();
        _keyboardHook = null;
        return false;
    }

    private void UpdateKeyboardHook()
    {
        // Publish open/closed transitions even while retaining a fallback hook.
        // A missing key-up must not poison Escape in the next Spotlight session.
        _keyboardState.Configure(!_disposed && _settings?.EnableSpotlight == true && _hwnd != IntPtr.Zero,
            !_nativeRegistered, _window?.IsSpotlightOpen == true);
        if (_disposed || _settings?.EnableSpotlight != true || _hwnd == IntPtr.Zero)
        {
            RemoveKeyboardHook();
            return;
        }
        if (!_nativeRegistered || _window?.IsSpotlightOpen == true)
        {
            EnsureKeyboardHook();
            return;
        }
        RemoveKeyboardHook();
    }

    private void Window_OpenStateChanged(object? sender, EventArgs e) => UpdateKeyboardHook();
    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateKeyboardHook();

    // A window closed under us (its owner went away, see TaskbarReveal) cannot open again: the next toggle makes a new one.
    private void Window_Closed(object? sender, EventArgs e)
    {
        if (sender is not SpotlightWindow window || !ReferenceEquals(window, _window)) return;
        window.OpenStateChanged -= Window_OpenStateChanged;
        window.IsVisibleChanged -= Window_IsVisibleChanged;
        window.Closed -= Window_Closed;
        _window = null;
        UpdateKeyboardHook();
    }

    private bool _fullscreenAppInFront;

    public void SetFullscreenAppInFront(bool inFront)
    {
        _fullscreenAppInFront = inFront;
        _window?.SetFullscreenAppInFront(inFront);
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_window))]
    private void EnsureWindow()
    {
        if (_window != null) return;
        _window = CreateWindow();
        if (_host != null) _window.Owner = _host;
        if (_settings != null) _window.ApplySettings(_settings);
    }

    // Spotlight as Start menu is opened all the time: build it once V-Notch has settled, not at the first Win tap,
    // where the letters typed during those 60 ms went to the app in front.
    private async Task PrepareWindowAsync(int generation)
    {
        await Task.Delay(PrepareDelay);
        if (_disposed || generation != _hostGeneration || _startHooks == null || _window != null) return;
        await _host!.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || generation != _hostGeneration || _startHooks == null || _window != null) return;
            EnsureWindow();
            new WindowInteropHelper(_window).EnsureHandle();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static readonly TimeSpan PrepareDelay = TimeSpan.FromSeconds(5);

    private SpotlightWindow CreateWindow()
    {
        var window = _windowFactory();
        window.SetFullscreenAppInFront(_fullscreenAppInFront);
        window.OpenStateChanged += Window_OpenStateChanged;
        window.IsVisibleChanged += Window_IsVisibleChanged;
        window.Closed += Window_Closed;
        return window;
    }

    private void RemoveKeyboardHook()
    {
        _keyboardState.Configure(false, false, false);
        _keyboardHook?.Dispose();
        _keyboardHook = null;
    }

    // Long enough for the opening and for the poll that notices the game is no longer in front.
    private static readonly TimeSpan OpeningTime = TimeSpan.FromSeconds(2);

    internal void ToggleSpotlight()
    {
        ProcessBackgroundMode.WakeFor(OpeningTime);
        if (_host is MainWindow { IsGreetingInteractionBlocked: true }) return;
        if (_disposed || _host == null || _settings?.EnableSpotlight != true) return;
        EnsureWindow();
        _window.RevealTaskbarOnNextOpen = _winTapToggle;
        _window.OpenRequestedAt = _pressedAt;
        _window.ToggleFromHotkey();
        UpdateKeyboardHook();
    }

    private void DisableHotkey()
    {
        if (_nativeRegistered) UnregisterHotKey(_hwnd, HotkeyId);
        _nativeRegistered = false;
        RemoveKeyboardHook();
    }

    private void Host_Closed(object? sender, EventArgs e) => DetachHost();

    /// <summary>A Win tap opens Spotlight instead of the Start menu; the Start button stays Windows'.</summary>
    private void UpdateStartReplacement()
    {
        bool wanted = !_disposed && _host != null && _hwnd != IntPtr.Zero
            && _settings?.EnableSpotlight == true && _settings.SpotlightReplacesStart;
        if (wanted == (_startHooks != null)) return;
        _startHooks?.Dispose();
        _startHooks = null;
        if (!wanted) return;

        var dispatcher = _host!.Dispatcher;
        int generation = _hostGeneration;
        _startHooks = new StartMenuHooks(() =>
        {
            // Still on the hook thread: with a game in front the UI thread is slowed down until told otherwise.
            ProcessBackgroundMode.WakeFor(OpeningTime);
            long pressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            // Not Input priority: that waits for a quiet input queue, and whatever is typed meanwhile goes to the app in front.
            dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
                (Action)(() => OnWinTap(generation, pressedAt)));
        });
        RuntimeLog.Log(LogTag, _startHooks.IsInstalled
            ? "Win key opens Spotlight"
            : "Start menu replacement unavailable");
        if (_startHooks.IsInstalled) PrepareWindowAsync(generation).SafeFireAndForget(LogTag);
    }

    private void OnWinTap(int generation, long pressedAt)
    {
        if (_disposed || generation != _hostGeneration) return;
        // Everywhere, fullscreen games included: Win opens Spotlight, a second Win closes it and the game gets the
        // foreground back (ParkWindow). (Telling a game from a frameless app such as Discord is guesswork anyway.)
        IntPtr foreground = GetForegroundWindow();
        string action = _window?.IsSpotlightOpen == true ? "close" : "open";
        RuntimeLog.Log(LogTag, $"Win tap ({action}), foreground {TaskbarReveal.Describe(foreground)}");
        // Like the Start menu, a Win tap brings an auto-hidden taskbar up while Spotlight is open.
        _winTapToggle = true;
        _pressedAt = pressedAt;
        try { ToggleSpotlight(); }
        finally { _winTapToggle = false; _pressedAt = 0; }
    }

    private void DetachHost()
    {
        ++_hostGeneration;
        DisableHotkey();
        _startHooks?.Dispose();
        _startHooks = null;
        if (_source is { IsDisposed: false }) _source.RemoveHook(WndProc);
        _source = null;
        if (_host != null) _host.Closed -= Host_Closed;
        _host = null;
        _hwnd = IntPtr.Zero;
        if (_window != null)
        {
            _window.OpenStateChanged -= Window_OpenStateChanged;
            _window.IsVisibleChanged -= Window_IsVisibleChanged;
            _window.Closed -= Window_Closed;
            _window.Shutdown();
            _window = null;
        }
    }

    public void Dispose()
    {
        var window = _window;
        DisposeCore();
        if (window != null)
            Task.Run(() => FlushWindowPersistenceAsync(window)).Wait(TimeSpan.FromSeconds(5));
    }

    private void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;
        DetachHost();
    }

    public async ValueTask DisposeAsync()
    {
        var window = _window;
        DisposeCore();
        if (window != null) await FlushWindowPersistenceAsync(window).ConfigureAwait(false);
    }

    private static async Task FlushWindowPersistenceAsync(SpotlightWindow window)
    {
        try { await window.FlushPersistenceAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or AggregateException)
        { RuntimeLog.Warn("SPOTLIGHT", $"Could not flush window preferences: {ex.Message}"); }
    }
}
