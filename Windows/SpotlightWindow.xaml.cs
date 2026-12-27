using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.Spotlight;
using VNotch.ViewModels;
using static VNotch.Services.Win32Interop;

namespace VNotch;

public partial class SpotlightWindow : Window
{
    public static Brush ChatIconBrush => Controls.SpotlightChatPalette.Icon;

    private const double ExpandedCornerRadius = 14;
    private const double NotchShadowBlurRadius = 20;
    private const double NotchShadowDepth = 4;
    private const int PageJump = 4;
    private const double StaleResultsOpacity = 0.55;
    private static readonly TimeSpan MorphDuration = TimeSpan.FromMilliseconds(420);
    private static readonly TimeSpan SearchingPanelGrace = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan QueryRestoreWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailureDisplayTime = TimeSpan.FromMilliseconds(2800);
    private readonly SpotlightViewModel _viewModel;
    private readonly SpotlightLauncher _launcher;
    private bool _allowClose;
    private bool _isClosing;
    private int _animationGeneration;
    private bool _launchInFlight;
    private string? _pendingLaunchQuery;
    private string? _pendingTodo;
    private string? _lastDismissedQuery;
    private DateTime _lastDismissedAtUtc;
    private UiScheduledTimer? _searchingGraceTimer;
    private int _searchingGraceGeneration;
    private bool _searchingPanelArmed;
    private UiScheduledTimer? _failureTimer;
    private int _failureGeneration;
    private static readonly TimeSpan ShakeCooldown = TimeSpan.FromMilliseconds(350);
    private DateTime _lastShakeAtUtc = DateTime.MinValue;
    private int _shakeGeneration;
    private int _launchGeneration;
    private bool _resultsDimmed;
    private bool _escBadgeVisible = true;
    private System.Windows.Controls.Border? _selectionGlide;
    private TranslateTransform? _glideTransform;
    private bool _glideVisible;
    private double _glideTargetY = double.NaN;
    private double _morphOpenWidth, _morphOpenHeight, _morphClosedHeight, _openingMorphHeightTarget;
    private bool _glideUpdateQueued;
    private bool _contentShown;
    private int _contentSizeGeneration;
    private bool _contentResizeQueued;
    private bool _searchHeightHeld;
    private double _contentHeightTarget = double.NaN;
    private long _contentHeightAnimationVersion;
    private bool _statusRefreshQueued;
    private bool _entranceActive;
    private bool _pendingContentReveal;
    private bool _entranceContentReserved;
    private SolidColorBrush? _shellBorderBrush;
    private DispatcherOperation? _freshEntranceOperation;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isParked;
    private double _unparkedWindowOpacity = 1;

    private IntPtr EnsureHwnd()
    {
        if (_hwnd != IntPtr.Zero) return _hwnd;
        try
        {
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
        }
        catch (Exception ex)
        {
            // Handle creation may fail if called before initialization or during window destruction.
            System.Diagnostics.Debug.WriteLine($"[Spotlight] EnsureHandle failed: {ex.Message}");
        }
        return _hwnd;
    }

    private bool _unparkedWindowHitTesting = true;
    private bool _unparkedWindowFocusable = true;
    private IntPtr _previousForegroundWindow;
    private CancellationTokenSource? _searchDebounceCts;
    internal ISpotlightMorphHost? MorphHostOverride { get; set; }
    internal bool SuppressForegroundActivationForTests { get; set; }
    internal bool IsSpotlightOpen => IsVisible && !_isParked;
    /// <summary>The next opening came from a Win tap: an auto-hidden taskbar comes up with it (see TaskbarReveal).</summary>
    internal bool RevealTaskbarOnNextOpen { get; set; }
    private TaskbarReveal.Loan? _taskbarLoan;
    // Whether the running close began because another app took the focus: to the user Spotlight was still open.
    private bool _closingFromFocusLoss;
    internal event EventHandler? OpenStateChanged;

    internal SpotlightWindow(SpotlightViewModel viewModel, SpotlightLauncher launcher, NotchSettings? settings = null,
        SpotlightAiService? aiService = null, IChatRepository? chatStore = null,
        Func<bool>? systemTransparencyOverride = null)
    {
        _systemTransparencyOverride = systemTransparencyOverride;
        _aiService = aiService ?? new SpotlightAiService();
        _chatStore = chatStore ?? new SpotlightChatStore();
        _chatSession = new VNotch.ApplicationServices.ChatSession(_chatStore);
        InitializeComponent();
        _searchMotion = new(SearchActivity, StatusPanel, SearchActivityRotation);
        LocalizedPresentation.Apply(this);
        // See-through by DWM instead of a layered window: the morph out of the notch moves and resizes this big
        // window every frame, and the layered path copied each of those frames back from the GPU.
        DwmTransparentWindow.Apply(this, System.Windows.Forms.Screen.PrimaryScreen?.DeviceName);
        if (settings != null) _settings = settings.Clone();
        _viewModel = viewModel;
        _viewModel.HistoryEnabled = _settings.EnableSpotlightHistory;
        _launcher = launcher;
        DataContext = viewModel;
        InitializeQuickLook();
        LoadAiHistory();
        RefreshLocalization();
        ApplyLiquidGlassSkin();
        SyncSearchIconState(animate: false);
        SearchActivity.IsVisibleChanged += (_, _) => _searchMotion.Refresh();
        AnimationConfig.ReduceMotionChanged += OnSearchMotionPreferenceChanged;

        // Activation from the global hotkey can land after ShowSpotlight has
        Activated += (_, _) =>
        {
            if (!_isParked
                && !_isClosing
                && _aiProviderMenu is not { IsOpen: true }
                && SearchBox.IsEnabled
                && !SearchBox.IsKeyboardFocused)
            {
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
            }
        };
        IsVisibleChanged += (_, args) =>
        {
            // Last-resort ownership invariant: no hidden Spotlight HWND may
            if (args.NewValue is false)
            {
                ReleaseMorphSession();
                StopGlowingCaretBlink();
            }
        };

        // The entrance morph publishes results while the shell is still at
        ResultsList.SizeChanged += OnResultsListSizeChanged;
        ResultsList.IsVisibleChanged += (_, _) => { if (!ResultsList.IsVisible) ResetSelectionGlide(); };
        Shell.SizeChanged += (_, _) => UpdateMorphContent();
        HomePanel.AppActivated += LaunchItem;
        // An app on the empty Spotlight's grid gets the same quick actions as a result.
        HomePanel.AppMenuRequested += (item, _) => OpenResultContextMenu(item);
        HomePanel.TrayActivated += OpenTrayMenu;

        // Never measure the ListBox from inside ObservableCollection's
        _viewModel.Results.CollectionChanged += OnViewModelResultsChanged;
        _viewModel.ResultsPublished += OnViewModelResultsPublished;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private bool _viewModelEventsDetached;

    private void OnResultsListSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleGlideUpdate();
    private void OnViewModelResultsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => ScheduleStatusRefresh();
    private void OnViewModelResultsPublished(object? sender, EventArgs e) => OnResultsPublished();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SpotlightViewModel.IsSearching)
            or nameof(SpotlightViewModel.HasNoResults)
            or nameof(SpotlightViewModel.IsWindowsSearchUnavailable)
            or nameof(SpotlightViewModel.IsFileSearchPartial))
        {
            if (args.PropertyName == nameof(SpotlightViewModel.IsSearching)
                && !_viewModel.IsSearching)
            {
                SetResultsDimmed(false);
                // The search finished empty; a queued Enter must never fire, but shake to notify
                if (_viewModel.Results.Count == 0 && _pendingLaunchQuery != null)
                {
                    _pendingLaunchQuery = null;
                    PlayShake();
                }
            }
            RefreshStatus();
        }
    }

    private void DetachViewModelEvents()
    {
        if (_viewModelEventsDetached) return;
        _viewModelEventsDetached = true;
        ResultsList.SizeChanged -= OnResultsListSizeChanged;
        _viewModel.Results.CollectionChanged -= OnViewModelResultsChanged;
        _viewModel.ResultsPublished -= OnViewModelResultsPublished;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    internal void RefreshLocalization()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(Loc.GetCulture().IetfLanguageTag);
        if (PlaceholderText != null)
        {
            PlaceholderText.Text = Loc.Get("spotlight.placeholder");
        }
        if (SearchBox != null)
        {
            SearchBox.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, Loc.Get("spotlight.placeholder"));
        }
        LocalizeAi();
        HomePanel?.RefreshLocalization();
        RefreshStatus();
        if (IsSpotlightOpen && !_isClosing && SearchBox != null && !_aiMode)
        {
            _viewModel.SearchAsync(SearchBox.Text).SafeFireAndForget("SPOTLIGHT-SEARCH");
        }
    }

    private bool _preparingGlassEntrance;
    private readonly OpeningClock _opening = new();

    /// <summary>When the key for the next opening was pressed (a Stopwatch timestamp), for the log.</summary>
    internal long OpenRequestedAt { get; set; }

    internal void ShowSpotlight()
    {
        if (_isClosing) return;
        _opening.Start(OpenRequestedAt);
        OpenRequestedAt = 0;
        _opening.Mark("wait");

        // Dismissing the surface does not end its conversation or active stream.
        bool reopenAi = _aiRequest != null || _settings.SpotlightDefaultAi;
        bool modeChanged = _aiMode != reopenAi;
        _aiMode = reopenAi;
        if (modeChanged) _lastDismissedQuery = string.Empty;
        AiPanel.Visibility = _aiMode ? Visibility.Visible : Visibility.Collapsed;
        LocalizeAi();
        UpdateAiAmbientGlow(_aiMode);
        SearchBox.IsEnabled = true;
        // The stream owns its live transcript control until it completes.
        if (_aiMode && _aiRequest == null) RenderAiHistory();
        _aiTranscriptExpiry?.Stop();
        SyncSearchIconState(animate: false);
        _glassResourceExpiry?.Stop();

        _previousForegroundWindow = GetForegroundWindow();
        int generation = ++_animationGeneration;
        InvalidateLaunchAttempt();
        ResetMorphVisuals();
        // Content may have updated while hidden. Clear its layout before the
        // entrance defers visibility changes, so an empty search cannot retain
        // the previous region's border and margins on its first visible frame.
        ResetContentRegion();
        // A restored query can publish instant results synchronously from the
        _entranceActive = !AnimationConfig.ReduceMotion;
        _viewModel.Reset();
        _pendingLaunchQuery = null;
        ClearLaunchFailure();
        SetResultsDimmed(false, animate: false);

        // An accidental dismissal (stray click, focus steal) should not cost
        bool restoreQuery = !string.IsNullOrEmpty(_lastDismissedQuery)
            && DateTime.UtcNow - _lastDismissedAtUtc < QueryRestoreWindow;
        SearchBox.Text = restoreQuery ? _lastDismissedQuery : string.Empty;
        if (restoreQuery) SearchBox.SelectAll();
        else if (!_aiMode) _viewModel.SearchAsync(string.Empty).SafeFireAndForget("SPOTLIGHT-SEARCH");
        if (!_aiMode && _settings.SpotlightReplacesStart)
        {
            if (HomePanel.HasContent) HomePanel.PlayReveal();
            LoadHome();
        }

        // Search mode may have left the results list/status visible. Re-sync
        // the whole surface so AI mode never reopens showing stale search UI.
        if (_aiMode) RefreshAiPanel();

        _preparingGlassEntrance = true;
        ApplyLiquidGlassSkin();
        // On a cold cache, allocate before the animation clocks start instead
        // of servicing a synchronous Send-priority request from the first capture.
        _liquidGlass?.PrepareGpuResources();
        _liquidGlass?.SetAnimating(true);

        // Acquire the source view before Show(). WPF can deactivate MainWindow
        SetMorphSessionActive(true);
        _opening.Mark("prepare");
        try
        {
            RefreshLocalization();
            if (_isParked) UnparkWindow();
            else if (!IsVisible)
            {
                Show();
                if (IsLiquidGlassEnabled && GlassBackdropHost.Visibility == Visibility.Visible)
                {
                    CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
                    CompositionTarget.Rendering += OnLiquidGlassFrameUpdate;
                }
            }
            if (IsLiquidGlassEnabled && !_gpuRefractionConfigured)
            {
                ConfigureGpuRefraction();
                ApplyLiquidGlassConfig();
                _liquidGlass?.PrepareGpuResources();
            }
            IntPtr hwnd = EnsureHwnd();
            _opening.Mark("window");
            // Reserve content against the same inner width used after the morph.
            Shell.BorderThickness = new Thickness(IsLiquidGlassEnabled ? 0 : 1);
            UpdateLayout();
            _opening.Mark("layout");
            bool revealTaskbar = RevealTaskbarOnNextOpen;
            RevealTaskbarOnNextOpen = false;
            FocusSearchBox(generation);
            _opening.Mark("focus");
            if (revealTaskbar) RevealTaskbar(hwnd);
            _opening.Mark("taskbar");
            PrepareEntranceContentReservation();
            _opening.Mark("content");

            var target = GetSpotlightTarget();
            Action startEntrance = PrepareEntrance(
                target.Left,
                target.Top,
                generation);
            UpdateLayout();
            _liquidGlass?.SetLiveRegion(GetGlassCaptureRegion());
            _preparingGlassEntrance = false;
            if (hwnd != IntPtr.Zero && IsLiquidGlassEnabled) _liquidGlass?.Start();
            _opening.Mark("entrance");
            ScheduleFreshEntranceAfterComposition(
                startEntrance,
                generation);
        }
        catch
        {
            _preparingGlassEntrance = false;
            CancelPendingFreshEntrance();
            ReleaseMorphSession();
            throw;
        }
    }

    private void ScheduleFreshEntranceAfterComposition(
        Action startEntrance,
        int generation)
    {
        CancelPendingFreshEntrance();
        // Start on the next dispatcher turn; opening must not wait for a
        // Magnifier frame or several composition pulses before becoming visible.
        // Loaded, not Input: WPF holds Input and below back while keys or mouse moves are waiting, so typing at once
        // delayed the animation.
        _freshEntranceOperation = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)(() =>
        {
            _freshEntranceOperation = null;
            if (generation != _animationGeneration || !IsSpotlightOpen || _isClosing) return;

            // Keep the translucent material while capture warms up. An opaque
            // fallback flashes black on cold opens and after resource expiry.
            Opacity = 1;
            _opening.Mark("first frame");
            startEntrance();
            FocusSearchBox(generation);
            _opening.Mark("start");
            _opening.FinishAfterFrames(static line => RuntimeLog.Log("SPOTLIGHT-HOTKEY", line));
        }));
    }

    private bool CancelPendingFreshEntrance()
    {
        DispatcherOperation? operation = _freshEntranceOperation;
        _freshEntranceOperation = null;
        return operation?.Abort() == true;
    }

    private void FocusSearchBox(int generation)
    {
        if (SuppressForegroundActivationForTests) return;
        ForceForeground();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        if (SearchBox.IsKeyboardFocused) return;

        // Windows can refuse the foreground switch while another process holds
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (generation != _animationGeneration || !IsSpotlightOpen || _isClosing) return;
            ForceForeground();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        });
    }

    /// <summary>
    /// A Win tap brings an auto-hidden taskbar up, as the Start menu does: it slides up next to the opening
    /// animation, then Spotlight is lent to it, which keeps it up (see TaskbarReveal).
    /// </summary>
    private void RevealTaskbar(IntPtr hwnd)
    {
        if (SuppressForegroundActivationForTests || _taskbarLoan != null || !TaskbarReveal.Nudge()) return;
        LendToTaskbarAsync(hwnd, _animationGeneration).SafeFireAndForget("TASKBAR-REVEAL");
    }

    private async Task LendToTaskbarAsync(IntPtr hwnd, int generation)
    {
        await Task.Delay(TaskbarReveal.SlideTime);
        // Closed meanwhile: the taskbar goes down by itself.
        if (generation != _animationGeneration || !IsSpotlightOpen || _isClosing || _allowClose) return;
        _taskbarLoan ??= TaskbarReveal.Lend(hwnd);
    }

    private void ReturnTaskbar()
    {
        if (_taskbarLoan is not { } loan) return;
        _taskbarLoan = null;
        TaskbarReveal.GiveBack(loan);
    }

    private void ForceForeground()
    {
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            Activate();
            return;
        }

        IntPtr foreground = GetForegroundWindow();
        if (foreground == hwnd)
        {
            Activate();
            return;
        }

        // When Spotlight is toggled from the low-level keyboard hook (Alt+Space
        uint thisThread = GetCurrentThreadId();
        uint foregroundThread = 0;
        if (foreground != IntPtr.Zero)
            foregroundThread = GetWindowThreadProcessId(foreground, out _);

        bool attached = foregroundThread != 0
            && foregroundThread != thisThread
            && AttachThreadInput(thisThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            Activate();
        }
        catch (InvalidOperationException)
        {
            // Window is mid-close; nothing to focus.
        }
        finally
        {
            if (attached) AttachThreadInput(thisThread, foregroundThread, false);
        }
    }

    internal void ToggleFromHotkey()
    {
        if (_isClosing && _closingFromFocusLoss)
        {
            // Closing by itself (another app took the focus): it still looked open, so this toggle closes it.
            RevealTaskbarOnNextOpen = false;
            DismissFromGlobalShortcut();
            return;
        }

        if (_isClosing)
        {
            bool revealTaskbar = RevealTaskbarOnNextOpen;
            RevealTaskbarOnNextOpen = false;
            ReverseExitToEntrance();
            // Opened again mid-way out: the taskbar, already on its way down, comes back up with it.
            if (revealTaskbar) RevealTaskbar(new WindowInteropHelper(this).Handle);
            return;
        }

        if (!IsSpotlightOpen)
        {
            ShowSpotlight();
            return;
        }

        RevealTaskbarOnNextOpen = false;
        DismissFromGlobalShortcut();
    }

    internal void DismissFromGlobalShortcut()
    {
        if (!IsSpotlightOpen) return;
        if (_isClosing)
        {
            // A repeated dismissal must finish an in-flight deactivation
            ++_animationGeneration;
            CompleteHide();
            _lastDismissedQuery = null;
            return;
        }

        HideSpotlight();
        // Toggling Spotlight away is an explicit abandon, unlike a focus loss;
        _lastDismissedQuery = null;
    }

    internal void HandleGlobalEscape()
    {
        if (!IsSpotlightOpen) return;
        if (EscapeQuickLook()) return;
        if (_aiMode) { EscapeAiMode(); return; }
        _pendingLaunchQuery = null;
        if (!_isClosing && !string.IsNullOrEmpty(SearchBox.Text))
        {
            // First Escape clears the query; a second one dismisses the window.
            SearchBox.Clear();
            SearchBox.Focus();
            return;
        }

        DismissFromGlobalShortcut();
    }

    internal void HideSpotlight([System.Runtime.CompilerServices.CallerMemberName] string reason = "")
    {
        if (!IsSpotlightOpen || _isClosing) return;
        RuntimeLog.Log("SPOTLIGHT-HOTKEY", $"Closing ({reason}, foreground {TaskbarReveal.Describe(GetForegroundWindow())})");
        _closingFromFocusLoss = false;
        EndQuickLook();
        CloseResultContextMenu();
        CloseAiProviderMenu();
        SaveAiHistory();
        StopAiActivity();
        _lastDismissedQuery = SearchBox.Text;
        _lastDismissedAtUtc = DateTime.UtcNow;
        _isClosing = true;
        // The taskbar slides away with the closing animation, not half a second after it.
        ReturnTaskbar();
        if (IsLiquidGlassEnabled)
        {
            CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
            CompositionTarget.Rendering += OnLiquidGlassFrameUpdate;
        }
        InvalidateLaunchAttempt();
        CancelSearchDebounce();
        _viewModel.CancelPendingSearch();
        SearchBox.IsEnabled = false;
        int generation = ++_animationGeneration;
        if (CancelPendingFreshEntrance())
        {
            // The live source was never hidden, so there is no morph frame to
            CompleteHide();
            return;
        }
        PlayExit(generation);
    }

    internal void Shutdown()
    {
        EndQuickLook();
        _quickLook.Changed -= OnQuickLookChanged;
        ++_animationGeneration;
        _allowClose = true;
        DetachViewModelEvents();
        CloseAiProviderMenu();
        CancelAiRequest();
        SaveAiHistory();
        StopAiActivity();
        CancelSearchDebounce();
        ClearLaunchFailure();
        CancelSearchingGrace();
        _glassResourceExpiry?.Dispose();
        _glassResourceExpiry = null;
        _aiTranscriptExpiry?.Dispose();
        _aiTranscriptExpiry = null;
        CancelPendingFreshEntrance();
        ClearMorphAnimations();
        ReleaseMorphSession();
        CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
        _liquidGlass?.Stop();
        DetachGpuRefraction();
        _liquidGlass?.Dispose();
        _liquidGlass = null;
        _viewModel.Dispose();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            HideSpotlight();
        }
        base.OnClosing(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = EnsureHwnd();
        if (_hwnd != IntPtr.Zero)
        {
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WindowProc);
        }
        if (IsLiquidGlassEnabled && IsSpotlightOpen && !_isClosing && !_preparingGlassEntrance)
        {
            _liquidGlass?.Start();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        RuntimeLog.Log("SPOTLIGHT-HOTKEY", $"Spotlight window destroyed (allowed {_allowClose})");
        DetachViewModelEvents();
        AnimationConfig.ReduceMotionChanged -= OnSearchMotionPreferenceChanged;
        _searchMotion.SetActive(false);
        ClearLaunchFailure();
        CancelSearchingGrace();
        _glassResourceExpiry?.Dispose();
        _glassResourceExpiry = null;
        CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
        _liquidGlass?.Stop();
        DetachGpuRefraction();
        _liquidGlass?.Dispose();
        _liquidGlass = null;
        _hwndSource?.RemoveHook(WindowProc);
        _hwndSource = null;
        _hwnd = IntPtr.Zero;
        base.OnClosed(e);
    }

    private IntPtr WindowProc(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (_isParked && message == WM_NCHITTEST)
        {
            handled = true;
            return new IntPtr(HTTRANSPARENT);
        }

        return IntPtr.Zero;
    }

    private void ParkWindow()
    {
        if (_isParked || !IsVisible) return;
        // Back to the notch before the previous app is active again, so the taskbar hides as usual.
        ReturnTaskbar();

        _unparkedWindowOpacity = Opacity;
        _unparkedWindowHitTesting = IsHitTestVisible;
        _unparkedWindowFocusable = Focusable;
        _isParked = true;
        OpenStateChanged?.Invoke(this, EventArgs.Empty);

        Keyboard.ClearFocus();
        Focusable = false;
        IsHitTestVisible = false;
        Opacity = 0;

        _liquidGlass?.ClearLiveRegion();
        RetainGlassForReopen();
        CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;

        // Hide() used to return activation to the previous foreground app.
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero
            && GetForegroundWindow() == hwnd
            && _previousForegroundWindow != IntPtr.Zero
            && _previousForegroundWindow != hwnd)
        {
            SetForegroundWindow(_previousForegroundWindow);
        }
        ApplyParkedOutOfSight();
    }

    private void UnparkWindow()
    {
        if (!_isParked) return;

        Opacity = _unparkedWindowOpacity;
        Focusable = _unparkedWindowFocusable;
        IsHitTestVisible = _unparkedWindowHitTesting;

        _isParked = false;
        ApplyParkedOutOfSight();
        OpenStateChanged?.Invoke(this, EventArgs.Empty);
        ApplyLiquidGlassSkin();
    }

    // Parked, this is still a shown see-through top-most window. Over a fullscreen game that alone makes Windows
    // compose every game frame instead of handing it straight to the display, so while one is in front the parked
    // window leaves the screen. Only then: a hidden HWND drops out of WPF's composition and reopens with an empty
    // first morph frame, which is why closing parks instead of hiding.
    private bool _fullscreenAppInFront;
    private bool _parkedOutOfSight;

    internal void SetFullscreenAppInFront(bool inFront)
    {
        _fullscreenAppInFront = inFront;
        ApplyParkedOutOfSight();
    }

    private void ApplyParkedOutOfSight()
    {
        bool hide = _fullscreenAppInFront && _isParked;
        if (hide == _parkedOutOfSight) return;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _parkedOutOfSight = hide;
        ShowWindow(hwnd, hide ? SW_HIDE : SW_SHOWNA);
    }

    private async void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Editing or sending takes precedence over a suggestion's presentation animation.
        ResetAiPromptReveal();
        // CompleteHide clears the input while closing. Reset its overlays even
        // then: reopening with an already-empty input raises no TextChanged.
        PlaceholderText.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        AutocompleteText.Visibility = Visibility.Collapsed;
        if (_allowClose || _isClosing) return;
        EndQuickLook();
        if (_aiMode)
        {
            UpdateGlowingCaret();
            PlayTypingAnimation();
            UpdateAiActionState();
            return;
        }
        PlayTypingAnimation();
        CloseResultContextMenu();
        UpdateGlowingCaret();
        CancelSearchingGrace();
        _pendingLaunchQuery = null;
        ClearLaunchFailure();

        CancelSearchDebounce();
        _searchInputPending = !string.IsNullOrEmpty(SearchBox.Text);
        // Invalidate the old query before starting its replacement.
        _viewModel.CancelPendingSearch();

        string currentText = SearchBox.Text;

        if (string.IsNullOrEmpty(currentText))
        {
            _searchDebounceCts = null;
            _searchInputPending = false;
            await _viewModel.SearchAsync(currentText);
            ScheduleStatusRefresh();
            return;
        }

        // Keep the current rows at full opacity while the replacement query
        // runs. Dimming and restoring on every keystroke creates a flash.

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            // The service debounces IPC and disk providers independently; cached
            // application results can start as soon as the input changes.
            if (token.IsCancellationRequested || _isClosing || _allowClose ||
                !ReferenceEquals(_searchDebounceCts, cts)) return;

            _searchInputPending = false;
            await _viewModel.SearchAsync(currentText);
            if (!token.IsCancellationRequested && !_isClosing && !_allowClose)
                ScheduleStatusRefresh();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Cancelled due to rapid typing or window closure
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("SPOTLIGHT-SEARCH", ex, "Unexpected error while handling search input");
        }
        finally
        {
            if (ReferenceEquals(_searchDebounceCts, cts)) _searchDebounceCts = null;
            cts.Dispose();
        }
    }

    private void CancelSearchDebounce()
    {
        _searchInputPending = false;
        var pending = _searchDebounceCts;
        _searchDebounceCts = null;
        pending?.Cancel(); // The owning handler disposes it in finally.
    }

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e) => UpdateGlowingCaret();

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e) => StopGlowingCaretBlink();

    private void SearchBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (SearchBox.SelectionLength > 0) ResetAiPromptReveal();
        UpdateGlowingCaret();
    }

    private void UpdateGlowingCaret()
    {
        if (!SearchBox.IsFocused || !IsVisible || SearchBox.SelectionLength > 0)
        {
            StopGlowingCaretBlink();
            return;
        }

        try
        {
            CaretGlow.Color = Colors.White;
            GlowingCaret.Background = Brushes.White;

            int textLength = SearchBox.Text?.Length ?? 0;
            int caretIndex = Math.Clamp(SearchBox.CaretIndex, 0, textLength);
            Rect rect = GetSearchBoxCaretRect(caretIndex, textLength);
            if (rect.IsEmpty)
            {
                SearchBox.UpdateLayout();
                rect = GetSearchBoxCaretRect(caretIndex, textLength);
            }

            double left = (!rect.IsEmpty && double.IsFinite(rect.Left)) ? Math.Max(2, rect.Left) : 2;
            if (SearchBox.ActualWidth > 4)
                left = Math.Min(left, SearchBox.ActualWidth - GlowingCaret.Width);

            GlowingCaret.Margin = new Thickness(left, 0, 0, 0);
            GlowingCaret.Visibility = Visibility.Visible;
            ResetGlowingCaretBlink();
        }
        catch
        {
            GlowingCaret.Margin = new Thickness(2, 0, 0, 0);
            GlowingCaret.Visibility = Visibility.Visible;
        }
    }

    private Rect GetSearchBoxCaretRect(int caretIndex, int textLength) =>
        caretIndex > 0 && caretIndex >= textLength
            ? SearchBox.GetRectFromCharacterIndex(textLength - 1, trailingEdge: true)
            : SearchBox.GetRectFromCharacterIndex(caretIndex, trailingEdge: false);

    private void ResetGlowingCaretBlink()
    {
        GlowingCaret.BeginAnimation(OpacityProperty, null);
        GlowingCaret.Opacity = 1.0;

        if (AnimationConfig.ReduceMotion) return;

        var blinkAnim = new DoubleAnimation
        {
            From = 1.0,
            To = 0.15,
            Duration = TimeSpan.FromMilliseconds(520),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        // A slow blink looks the same at 30 fps. At the display rate, a blink left running behind a closed Spotlight
        // kept every window of the app repainting at 165 Hz (a third of a core) until the next restart.
        Timeline.SetDesiredFrameRate(blinkAnim, CaretBlinkFps);
        GlowingCaret.BeginAnimation(OpacityProperty, blinkAnim);
    }

    private const int CaretBlinkFps = 30;

    private void StopGlowingCaretBlink()
    {
        GlowingCaret.BeginAnimation(OpacityProperty, null);
        GlowingCaret.Visibility = Visibility.Collapsed;
    }

    private void PlayTypingAnimation()
    {
        if (AnimationConfig.ReduceMotion) return;

        var caretGlowBurst = new DoubleAnimationUsingKeyFrames();
        caretGlowBurst.KeyFrames.Add(new LinearDoubleKeyFrame(10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        caretGlowBurst.KeyFrames.Add(new EasingDoubleKeyFrame(18, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(35)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        caretGlowBurst.KeyFrames.Add(new EasingDoubleKeyFrame(10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        Timeline.SetDesiredFrameRate(caretGlowBurst, AnimationConfig.TargetFps);
        CaretGlow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, caretGlowBurst);

    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct VnQuickActionsSlideMotionOut
    {
        public double ResultsFromX;
        public double ResultsToX;
        public double ActionsFromX;
        public double ActionsToX;
        public double ItemSlideX;
        public int ExitDurationMs;
        public int EnterDurationMs;
        public int StaggerStepMs;
    }

    [LibraryImport("VNotch.Native", EntryPoint = "vn_animation_compute_spotlight_quick_actions_motion")]
    private static unsafe partial int NativeComputeSpotlightQuickActionsMotion(
        byte entering,
        double viewportWidth,
        byte reducedMotion,
        VnQuickActionsSlideMotionOut* outMotion);

    private ContextMenu? _activeResultMenu;
    private int _activeResultMenuIndex = -1;
    private bool _quickActionsOpen;
    private int _quickActionsSlideVersion;
    private readonly List<Action> _quickActionCallbacks = new();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_personalizationOpen) return;
        if (HandleResultMenuKey(e)) return;
        if (HandleAiKey(e)) return;
        if (TryHandleQuickLookSpace(e)) return;
        // Navigation keys must be intercepted on the tunnel: the search box's
        if (e.Key == Key.Down)
        {
            MoveSelection(1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up || (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            MoveSelection(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.PageDown)
        {
            MoveSelection(PageJump);
            e.Handled = true;
        }
        else if (e.Key == Key.PageUp)
        {
            MoveSelection(-PageJump);
            e.Handled = true;
        }
        else if ((e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.None && CanOpenQuickActionsFromCaret()) ||
                 e.Key == Key.Apps ||
                 (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            if (_viewModel.SelectedResult is { } selected)
            {
                // Opening is a one-shot command. Repeated input must not rebuild
                // the active panel, reset its selection, or restart its animation.
                if (!_quickActionsOpen && !e.IsRepeat)
                    OpenResultContextMenu(selected);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            HandleGlobalEscape();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (e.IsRepeat && _viewModel.SelectedResult == null)
            {
                e.Handled = true;
                return;
            }

            ModifierKeys modifiers = Keyboard.Modifiers;
            if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) LaunchSelectedElevated();
            else if ((modifiers & ModifierKeys.Control) != 0) RevealSelected();
            else LaunchSelected();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            CopySelected();
            e.Handled = true;
        }
        else if (e.Key is >= Key.D1 and <= Key.D9 && Keyboard.Modifiers == ModifierKeys.Control)
        {
            int index = e.Key - Key.D1;
            if (index < _viewModel.Results.Count)
            {
                _viewModel.SelectedResult = _viewModel.Results[index];
                LaunchSelected();
            }
            e.Handled = true;
        }
    }

    private bool CanOpenQuickActionsFromCaret() =>
        _viewModel.SelectedResult != null &&
        SearchBox.SelectionLength == 0 &&
        SearchBox.CaretIndex >= (SearchBox.Text?.Length ?? 0);

    private bool HandleResultMenuKey(KeyEventArgs e)
    {
        if (e.Handled || !_quickActionsOpen || _quickActionCallbacks.Count == 0)
            return false;

        int count = _quickActionCallbacks.Count;
        if (e.Key == Key.Down || (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None))
        {
            SelectQuickActionIndex(_activeResultMenuIndex < 0 ? 0 : _activeResultMenuIndex + 1, animateGlide: true);
            e.Handled = true;
            return true;
        }
        if (e.Key == Key.Up || (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            SelectQuickActionIndex(_activeResultMenuIndex <= 0 ? count - 1 : _activeResultMenuIndex - 1, animateGlide: true);
            e.Handled = true;
            return true;
        }
        if (e.Key is Key.Enter or Key.Space)
        {
            int idx = _activeResultMenuIndex >= 0 && _activeResultMenuIndex < count ? _activeResultMenuIndex : 0;
            Action callback = _quickActionCallbacks[idx];
            CloseResultContextMenu(animate: false);
            callback();
            e.Handled = true;
            return true;
        }
        if (e.Key is Key.Left or Key.Escape)
        {
            CloseResultContextMenu(animate: true);
            if (IsSpotlightOpen && !_isClosing && !_personalizationOpen)
                SearchBox.Focus();
            e.Handled = true;
            return true;
        }
        return false;
    }

    private void QuickActionsBack_Click(object sender, RoutedEventArgs e)
    {
        CloseResultContextMenu(animate: true);
        if (IsSpotlightOpen && !_isClosing && !_personalizationOpen)
            SearchBox.Focus();
    }

    private readonly List<System.Windows.Shapes.Path> _quickActionRightIcons = new();
    private readonly List<ScaleTransform> _quickActionIconScales = new();

    private void SelectQuickActionIndex(int index, bool animateGlide)
    {
        int count = _quickActionCallbacks.Count;
        if (count == 0) return;
        _activeResultMenuIndex = ((index % count) + count) % count;

        if (_activeResultMenu != null)
        {
            for (int i = 0; i < _activeResultMenu.Items.Count; i++)
            {
                if (_activeResultMenu.Items[i] is MenuItem mi)
                    mi.Tag = i == _activeResultMenuIndex ? "Selected" : null;
            }
        }

        bool animateIcons = animateGlide && !AnimationConfig.ReduceMotion;
        for (int i = 0; i < _quickActionRightIcons.Count; i++)
        {
            bool isSelected = i == _activeResultMenuIndex;
            double targetOpacity = isSelected ? 0.96 : 0.56;
            double targetScale = isSelected ? 1.1 : 1.0;
            var icon = _quickActionRightIcons[i];
            if (animateIcons)
            {
                // The selected icon hops up on Press; the one it left settles back the same way.
                Motion.To(icon, OpacityProperty, targetOpacity, Motion.Press);
                if (i < _quickActionIconScales.Count)
                {
                    Motion.To(_quickActionIconScales[i], ScaleTransform.ScaleXProperty, targetScale, Motion.Press);
                    Motion.To(_quickActionIconScales[i], ScaleTransform.ScaleYProperty, targetScale, Motion.Press);
                }
            }
            else
            {
                Motion.Stop(icon, OpacityProperty, targetOpacity);
                if (i < _quickActionIconScales.Count)
                {
                    Motion.Stop(_quickActionIconScales[i], ScaleTransform.ScaleXProperty, targetScale);
                    Motion.Stop(_quickActionIconScales[i], ScaleTransform.ScaleYProperty, targetScale);
                }
            }
        }

        UpdateQuickActionsSelectionGlide(animateGlide);
    }

    private void UpdateQuickActionsSelectionGlide(bool animate)
    {
        if (!_quickActionsOpen || _activeResultMenuIndex < 0 || _activeResultMenuIndex >= QuickActionsItems.Children.Count)
        {
            QuickActionsSelectionGlide.Opacity = 0;
            return;
        }

        if (QuickActionsItems.Children[_activeResultMenuIndex] is not FrameworkElement row)
            return;

        QuickActionsItems.UpdateLayout();
        double rowHeight = row.ActualHeight > 0 ? row.ActualHeight : 38;
        double rowWidth = row.ActualWidth > 0 ? row.ActualWidth : Math.Max(120, Shell.ActualWidth - 18);
        Point offset = row.TranslatePoint(new Point(0, 0), QuickActionsItems);
        double targetY = double.IsFinite(offset.Y) ? offset.Y : _activeResultMenuIndex * (rowHeight + 4);

        QuickActionsSelectionGlide.Margin = new Thickness(row.Margin.Left, 0, row.Margin.Right, 0);
        QuickActionsSelectionGlide.Width = rowWidth;
        QuickActionsSelectionGlide.Height = rowHeight;
        QuickActionsSelectionGlide.Opacity = 1;

        if (!animate || AnimationConfig.ReduceMotion)
        {
            Motion.Stop(QuickActionsGlideTransform, TranslateTransform.YProperty, targetY);
            return;
        }

        // Held arrow keys retarget the glide while it moves; the spring carries its speed into the next row.
        Motion.To(QuickActionsGlideTransform, TranslateTransform.YProperty, targetY, Motion.Glide);
    }

    private double MeasureTargetContentHeight()
    {
        var inset = ContentRegion.BorderThickness;
        var padding = ContentRegion.Padding;
        double baseWidth = _entranceActive && _morphOpenWidth > 0 ? ShellContent.Width
            : ContentRegion.ActualWidth > 0 ? ContentRegion.ActualWidth : Shell.ActualWidth;
        double width = Math.Max(1, baseWidth - inset.Left - inset.Right - padding.Left - padding.Right);

        Visibility savedResultsVis = ResultsList.Visibility;
        Visibility savedActionsVis = QuickActionsPanel.Visibility;
        if (_quickActionsOpen && ResultsList.Visibility == Visibility.Visible)
            ResultsList.Visibility = Visibility.Collapsed;
        else if (!_quickActionsOpen && QuickActionsPanel.Visibility == Visibility.Visible)
            QuickActionsPanel.Visibility = Visibility.Collapsed;

        InvalidateMeasureRecursive(ContentRegion.Child);
        ContentRegion.Child.Measure(new Size(width, double.PositiveInfinity));
        double desiredHeight = ContentRegion.Child.DesiredSize.Height;

        ResultsList.Visibility = savedResultsVis;
        QuickActionsPanel.Visibility = savedActionsVis;

        return desiredHeight + inset.Top + inset.Bottom + padding.Top + padding.Bottom;
    }

    private static void InvalidateMeasureRecursive(DependencyObject? root)
    {
        if (root is not UIElement element) return;
        element.InvalidateMeasure();
        int count = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < count; i++)
        {
            InvalidateMeasureRecursive(VisualTreeHelper.GetChild(element, i));
        }
    }

    private void AnimateQuickActionsViewportHeight(double? lockedOldHeight = null)
    {
        if (!_contentShown || _entranceActive) return;
        double oldHeight = lockedOldHeight is > 0 ? lockedOldHeight.Value : ContentRegion.ActualHeight;
        if (oldHeight <= 0)
        {
            ScheduleContentResize();
            return;
        }

        int generation = ++_contentSizeGeneration;
        ContentRegion.Height = oldHeight;
        ContentRegion.ClipToBounds = true;

        double target = MeasureTargetContentHeight();
        if (!double.IsFinite(target) || Math.Abs(target - oldHeight) < 1)
        {
            ++_contentHeightAnimationVersion;
            _contentHeightTarget = target;
            ContentRegion.BeginAnimation(HeightProperty, null);
            ContentRegion.Height = double.NaN;
            ContentRegion.ClipToBounds = false;
            return;
        }

        BeginContentHeightAnimation(oldHeight, target, generation);
    }

    private unsafe void CloseResultContextMenu(bool animate = false)
    {
        if (_activeResultMenu is { IsOpen: true } popupMenu)
            popupMenu.IsOpen = false;
        _activeResultMenu = null;
        _activeResultMenuIndex = -1;

        if (!_quickActionsOpen) return;
        _quickActionsOpen = false;
        _resultMenuOpen = false;
        int slideGen = ++_quickActionsSlideVersion;

        bool canAnimate = animate && !AnimationConfig.ReduceMotion && IsSpotlightOpen && !_isClosing;
        if (!canAnimate)
        {
            ResetQuickActionsPanelImmediate(0, Visibility.Collapsed);
            ResetResultsListImmediate(hitTestVisible: true,
                visibility: _viewModel.Results.Count > 0 ? Visibility.Visible : null);
            ScheduleContentResize();
            ScheduleGlideUpdate();
            return;
        }

        VnQuickActionsSlideMotionOut motion;
        NativeComputeSpotlightQuickActionsMotion(0, Shell.ActualWidth, 0, &motion);

        double lockedHeight = ContentRegion.ActualHeight;
        if (lockedHeight > 0)
        {
            ContentRegion.Height = lockedHeight;
            ContentRegion.ClipToBounds = true;
        }

        ResultsList.Visibility = Visibility.Visible;
        ResultsList.IsHitTestVisible = true;
        QuickActionsPanel.IsHitTestVisible = false;

        // The menu leaves on Exit from wherever its own entrance got to; the results come back on Tile.
        Motion.To(QuickActionsTranslate, TranslateTransform.XProperty, motion.ActionsToX, Motion.Exit);
        Motion.To(QuickActionsTranslate, TranslateTransform.YProperty, -4, Motion.Exit);
        Motion.To(QuickActionsPanel, OpacityProperty, 0, Motion.Exit, done: () =>
        {
            if (slideGen != _quickActionsSlideVersion || _quickActionsOpen) return;
            ResetQuickActionsPanelImmediate(0, Visibility.Collapsed);
        });

        Motion.To(ResultsListTranslate, TranslateTransform.XProperty, motion.ResultsToX, Motion.Tile, from: motion.ResultsFromX);
        Motion.To(ResultsListTranslate, TranslateTransform.YProperty, 0, Motion.Tile, from: -8);
        Motion.To(ResultsList, OpacityProperty, 1, Motion.Tile, from: 0);

        AnimateQuickActionsViewportHeight(lockedHeight);
        ScheduleGlideUpdate();
    }

    private void ResultItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: SpotlightSearchItem item }) return;
        _viewModel.SelectedResult = item;
        LaunchSelected();
        // If the launch failed and the window stays open, typing must keep working.
        if (IsSpotlightOpen && !_isClosing) SearchBox.Focus();
    }

    // A row's hover surface lights up on Press and goes on Exit, from wherever it is, so sweeping the pointer
    // across the list never restarts a half-lit row from dark.
    private void ResultItem_MouseEnter(object sender, MouseEventArgs e) => SetResultRowHover(sender, true);

    private void ResultItem_MouseLeave(object sender, MouseEventArgs e) => SetResultRowHover(sender, false);

    private static void SetResultRowHover(object sender, bool hovered)
    {
        if (sender is not ListBoxItem row || row.Template?.FindName("HoverSurface", row) is not Border surface) return;
        Motion.To(surface, OpacityProperty, hovered ? 1 : 0, hovered ? Motion.Press : Motion.Exit);
    }

    private void ResultItem_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: SpotlightSearchItem item }) return;
        OpenResultContextMenu(item);
        e.Handled = true;
    }

    private unsafe ContextMenu OpenResultContextMenu(SpotlightSearchItem item)
    {
        _viewModel.SelectedResult = item;
        _quickActionCallbacks.Clear();
        _quickActionRightIcons.Clear();
        _quickActionIconScales.Clear();
        QuickActionsItems.Children.Clear();

        var menu = BuildResultContextMenu(item);
        BindQuickActionsHeader(item);

        VnQuickActionsSlideMotionOut motion;
        NativeComputeSpotlightQuickActionsMotion(1, Shell.ActualWidth, AnimationConfig.ReduceMotion ? (byte)1 : (byte)0, &motion);

        var sfPro = (FontFamily)FindResource("SFProDisplay");
        var primaryBrush = (Brush)FindResource("TitleTextBrush");
        var hoverBrush = (Brush)FindResource("HoverItemBrush");

        for (int i = 0; i < menu.Items.Count; i++)
        {
            if (menu.Items[i] is not MenuItem mi) continue;
            AddQuickActionRow(mi, motion, sfPro, primaryBrush, hoverBrush);
        }

        ShowQuickActionsPanel(menu, motion);
        return menu;
    }

    private ContextMenu BuildResultContextMenu(SpotlightSearchItem item)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("SpotlightContextMenuStyle") };
        if (item.Kind == SpotlightResultKind.Calculation)
        {
            AddMenuItem(menu, Loc.Get("spotlight.copy"), () =>
            {
                if (TryCopyToClipboard(item.Target)) HideSpotlight();
            }, QuickActionCopyGeometry);
        }
        else
        {
            AddMenuItem(menu, item.Kind == SpotlightResultKind.SystemAction ? item.Title : Loc.Get("spotlight.open"), LaunchSelected, QuickActionOpenGeometry);
            if (SpotlightLauncher.CanLaunchElevated(item))
                AddMenuItem(menu, Loc.Get("spotlight.runAsAdmin"), LaunchSelectedElevated, QuickActionAdminGeometry);
            if (SpotlightLauncher.CanReveal(item))
                AddMenuItem(menu, Loc.Get("spotlight.reveal"), RevealSelected, QuickActionFolderGeometry);
            if (SpotlightLauncher.GetCopyableText(item) != null)
                AddMenuItem(menu, Loc.Get("spotlight.copyPath"), CopySelected, QuickActionCopyGeometry);
            // Like the Start menu: to Windows' installed apps, where the app is removed (with Windows' own questions).
            if (SpotlightLauncher.CanUninstall(item))
                AddMenuItem(menu, Loc.Get("spotlight.uninstall"), OpenUninstallSettings, QuickActionUninstallGeometry);
        }

        AddPersonalizationActions(menu, item);
        return menu;
    }

    private void BindQuickActionsHeader(SpotlightSearchItem item)
    {
        var presentation = new SpotlightResultPresentation(item);
        QuickActionsTargetIcon.Source = item.Icon;
        QuickActionsTargetIcon.Visibility = item.Icon != null ? Visibility.Visible : Visibility.Collapsed;
        QuickActionsTargetSolidIcon.Data = presentation.SolidIcon;
        QuickActionsTargetSolidBox.Visibility = item.Icon == null && QuickActionsTargetSolidIcon.Data != null ? Visibility.Visible : Visibility.Collapsed;
        QuickActionsTargetTitle.Text = presentation.DisplayTitle;
        QuickActionsTargetSubtitle.Text = presentation.DisplaySubtitle;
        QuickActionsTargetSubtitle.Visibility = string.IsNullOrWhiteSpace(QuickActionsTargetSubtitle.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddQuickActionRow(
        MenuItem mi,
        VnQuickActionsSlideMotionOut motion,
        FontFamily sfPro,
        Brush primaryBrush,
        Brush hoverBrush)
    {
        int actionIndex = _quickActionCallbacks.Count;
        Action callback = () => mi.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        _quickActionCallbacks.Add(callback);

        var rowTranslate = new TranslateTransform(motion.ItemSlideX, 0);
        var hoverSurface = new Border
        {
            Background = hoverBrush,
            CornerRadius = new CornerRadius(8),
            Opacity = 0,
            IsHitTestVisible = false
        };

        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.Children.Add(new TextBlock
        {
            Text = mi.Header?.ToString() ?? string.Empty,
            FontFamily = sfPro,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = primaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        double initialOpacity = actionIndex == 0 ? 0.96 : 0.56;
        double initialScale = actionIndex == 0 ? 1.1 : 1.0;
        var iconScale = new ScaleTransform(initialScale, initialScale);
        var rightIcon = new System.Windows.Shapes.Path
        {
            Data = mi.DataContext as Geometry ?? QuickActionOpenGeometry,
            Fill = Brushes.White,
            Stretch = Stretch.None,
            Opacity = initialOpacity,
            IsHitTestVisible = false
        };
        var iconCanvas = new Canvas { Width = 24, Height = 24 };
        iconCanvas.Children.Add(rightIcon);
        var iconViewbox = new Viewbox
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(14, 0, 2, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = iconScale,
            IsHitTestVisible = false,
            Child = iconCanvas
        };
        Grid.SetColumn(iconViewbox, 1);
        rowGrid.Children.Add(iconViewbox);
        _quickActionRightIcons.Add(rightIcon);
        _quickActionIconScales.Add(iconScale);

        var rowContainer = new Grid
        {
            Margin = new Thickness(9, 1, 9, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            RenderTransform = rowTranslate
        };
        rowContainer.Children.Add(hoverSurface);
        rowContainer.Children.Add(new Border { Padding = new Thickness(15, 7, 15, 7), Child = rowGrid });

        rowContainer.MouseEnter += (_, _) =>
        {
            SelectQuickActionIndex(actionIndex, animateGlide: true);
            Motion.To(hoverSurface, OpacityProperty, 1, Motion.Press);
        };
        rowContainer.MouseLeave += (_, _) => Motion.To(hoverSurface, OpacityProperty, 0, Motion.Exit);
        rowContainer.MouseLeftButtonUp += (_, me) =>
        {
            CloseResultContextMenu(animate: false);
            callback();
            me.Handled = true;
        };

        QuickActionsItems.Children.Add(rowContainer);
        AnimateQuickActionRowEntrance(rowContainer, rowTranslate, rightIcon, iconScale, actionIndex, initialOpacity, initialScale, motion);
    }

    private static void AnimateQuickActionRowEntrance(
        Grid rowContainer,
        TranslateTransform rowTranslate,
        System.Windows.Shapes.Path rightIcon,
        ScaleTransform iconScale,
        int actionIndex,
        double initialOpacity,
        double initialScale,
        VnQuickActionsSlideMotionOut motion)
    {
        if (AnimationConfig.ReduceMotion || motion.EnterDurationMs <= 0)
        {
            rowTranslate.X = 0;
            rowTranslate.Y = 0;
            return;
        }

        // The icon enters one stagger step behind its row.
        var delay = Motion.Stagger(actionIndex);
        var iconDelay = Motion.Stagger(actionIndex + 1);
        Motion.To(rowTranslate, TranslateTransform.XProperty, 0, Motion.Tile, from: motion.ItemSlideX, delay: delay);
        Motion.To(rowTranslate, TranslateTransform.YProperty, 0, Motion.Tile, from: -5, delay: delay);
        Motion.To(rowContainer, OpacityProperty, 1, Motion.Tile, from: 0, delay: delay);
        Motion.To(rightIcon, OpacityProperty, initialOpacity, Motion.Tile, from: 0, delay: iconDelay);
        Motion.To(iconScale, ScaleTransform.ScaleXProperty, initialScale, Motion.Tile, from: 0.68, delay: iconDelay);
        Motion.To(iconScale, ScaleTransform.ScaleYProperty, initialScale, Motion.Tile, from: 0.68, delay: iconDelay);
    }

    private void ShowQuickActionsPanel(ContextMenu menu, VnQuickActionsSlideMotionOut motion)
    {
        double lockedHeight = ContentRegion.ActualHeight;
        if (lockedHeight > 0 && !AnimationConfig.ReduceMotion)
        {
            ContentRegion.Height = lockedHeight;
            ContentRegion.ClipToBounds = true;
        }

        _activeResultMenu = menu;
        _quickActionsOpen = true;
        _resultMenuOpen = true;
        int slideGen = ++_quickActionsSlideVersion;

        QuickActionsPanel.Visibility = Visibility.Visible;
        QuickActionsPanel.IsHitTestVisible = true;
        SelectQuickActionIndex(0, animateGlide: false);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_quickActionsOpen)
                UpdateQuickActionsSelectionGlide(animate: false);
        });

        if (AnimationConfig.ReduceMotion || motion.EnterDurationMs <= 0)
        {
            ResetResultsListImmediate(visibility: Visibility.Collapsed);
            ResetQuickActionsPanelImmediate(1);
            ScheduleContentResize();
            return;
        }

        ResultsList.IsHitTestVisible = false;
        // The results leave on Exit from wherever they are (they may still be coming back from the last
        // menu); the menu arrives on Tile.
        Motion.To(ResultsListTranslate, TranslateTransform.XProperty, motion.ResultsToX, Motion.Exit);
        Motion.To(ResultsListTranslate, TranslateTransform.YProperty, -4, Motion.Exit);
        Motion.To(ResultsList, OpacityProperty, 0, Motion.Exit, done: () =>
        {
            if (slideGen != _quickActionsSlideVersion || !_quickActionsOpen) return;
            ResetResultsListImmediate(hitTestVisible: true, visibility: Visibility.Collapsed);
        });

        Motion.To(QuickActionsTranslate, TranslateTransform.XProperty, motion.ActionsToX, Motion.Tile, from: motion.ActionsFromX);
        Motion.To(QuickActionsTranslate, TranslateTransform.YProperty, 0, Motion.Tile, from: -8);
        Motion.To(QuickActionsPanel, OpacityProperty, 1, Motion.Tile, from: 0);

        AnimateQuickActionsViewportHeight(lockedHeight);
    }

    private void AddMenuItem(ContextMenu menu, string header, Action action, Geometry? iconGeometry = null)
    {
        var menuItem = new MenuItem
        {
            Header = header,
            DataContext = iconGeometry,
            Style = (Style)FindResource("SpotlightMenuItemStyle")
        };
        menuItem.Click += (_, _) => action();
        menu.Items.Add(menuItem);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        // ApplicationIdle can be starved by the notch's continuous media/render
        int generation = _animationGeneration;
        Dispatcher.BeginInvoke(() =>
        {
            // Active again by now: nothing was lost.
            if (generation != _animationGeneration || !IsSpotlightOpen || _isClosing || _personalizationOpen || _resultMenuOpen || IsActive
                || _aiProviderMenu is { IsOpen: true }) return;
            HideSpotlight();
            _closingFromFocusLoss = _isClosing;
        }, DispatcherPriority.Input);
    }

    private void MoveSelection(int direction)
    {
        _pendingLaunchQuery = null;
        int count = _viewModel.Results.Count;
        if (count == 0) return;
        int current = ResultsList.SelectedIndex;
        int next;
        if (current < 0) next = direction > 0 ? 0 : count - 1;
        else if (Math.Abs(direction) == 1) next = (current + direction + count) % count;
        else next = Math.Clamp(current + direction, 0, count - 1);
        ResultsList.SelectedIndex = next;
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
        FollowQuickLookSelection();
    }

    private void LaunchSelected() => LaunchSelectedAsync().SafeFireAndForget("SPOTLIGHT-LAUNCH");

    private Task LaunchSelectedAsync() => LaunchItemAsync(_viewModel.SelectedResult);

    private void OpenUninstallSettings() =>
        LaunchItem(SpotlightSystemCatalog.Find(SpotlightLauncher.UninstallPage)?.CreateItem());

    private void LaunchItem(SpotlightSearchItem? selected) => LaunchItemAsync(selected).SafeFireAndForget("SPOTLIGHT-LAUNCH");

    private async Task LaunchItemAsync(SpotlightSearchItem? selected)
    {
        if (selected == null)
        {
            // Honor a fast type-and-Enter: launch the top result when the
            // background search finishes. If not searching or no results, shake.
            if (_viewModel.IsSearching && !string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                _pendingLaunchQuery = SearchBox.Text;
            }
            else if (!string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                PlayShake();
            }
            return;
        }
        if (_launchInFlight) return;

        if (selected.Kind == SpotlightResultKind.AddTodo)
        {
            _pendingTodo = selected.Target;
            HideSpotlight();
            return;
        }

        if (selected.Kind == SpotlightResultKind.Calculation)
        {
            if (TryCopyToClipboard(selected.Target)) HideSpotlight();
            return;
        }
        string launchQuery = SearchBox.Text;

        int launchGeneration = ++_launchGeneration;
        int sessionGeneration = _animationGeneration;
        _launchInFlight = true;
        try
        {
            bool confirmed = false;
            if (SpotlightSystemCatalog.RequiresConfirmation(selected))
            {
                _personalizationOpen = true;
                try
                {
                    confirmed = Windows.ConfirmationDialog.Show(this,
                        Loc.Get("spotlight.system.confirmMessage", selected.Title),
                        title: selected.Title, confirmText: selected.Title,
                        style: Windows.ConfirmationDialog.DialogStyle.Danger);
                }
                finally { _personalizationOpen = false; }
                if (!confirmed || !CanCompleteLaunch(launchGeneration, sessionGeneration))
                {
                    if (IsSpotlightOpen && !_isClosing) SearchBox.Focus();
                    return;
                }
            }
            // ShellExecute can block for hundreds of ms on cold starts; keep
            // the UI thread responsive so mouse exits or clicks can still abort.
            long launchStart = System.Diagnostics.Stopwatch.GetTimestamp();
            bool launched = await Task.Run(() => _launcher.TryLaunchAsync(selected, confirmed), CancellationToken.None);
            RuntimeLog.Log("SPOTLIGHT-LAUNCH", $"{selected.Kind} handed to Windows in {System.Diagnostics.Stopwatch.GetElapsedTime(launchStart).TotalMilliseconds:0} ms");
            // A successful launch can deactivate Spotlight before ShellExecute
            // returns. Record the captured query even if its UI session closed.
            if (launched) _viewModel.RecordLaunch(selected, launchQuery);
            if (!CanCompleteLaunch(launchGeneration, sessionGeneration)) return;
            if (launched)
            {
                HideSpotlight();
            }
            else
            {
                ShowLaunchFailure(selected);
            }
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("SPOTLIGHT-LAUNCH", ex, "Launch failed");
        }
        finally
        {
            if (launchGeneration == _launchGeneration) _launchInFlight = false;
        }
    }

    private void LaunchSelectedElevated() => LaunchElevated(_viewModel.SelectedResult);

    private void LaunchElevated(SpotlightSearchItem? selected) => LaunchElevatedAsync(selected).SafeFireAndForget("SPOTLIGHT-LAUNCH");

    private async Task LaunchElevatedAsync(SpotlightSearchItem? selected)
    {
        if (selected == null)
        {
            if (!string.IsNullOrWhiteSpace(SearchBox.Text)) PlayShake();
            return;
        }
        if (_launchInFlight) return;
        if (!SpotlightLauncher.CanLaunchElevated(selected))
        {
            // Store apps cannot take the runas verb; a plain launch beats a dead key.
            await LaunchItemAsync(selected);
            return;
        }

        string launchQuery = SearchBox.Text;
        int launchGeneration = ++_launchGeneration;
        int sessionGeneration = _animationGeneration;
        _launchInFlight = true;
        try
        {
            bool cancelled = false;
            bool launched = await Task.Run(() => _launcher.TryLaunchElevated(selected, out cancelled), CancellationToken.None);
            // A successful launch can deactivate Spotlight before ShellExecute
            // returns. Record the captured query even if its UI session closed.
            if (launched) _viewModel.RecordLaunch(selected, launchQuery);
            if (!CanCompleteLaunch(launchGeneration, sessionGeneration)) return;
            if (launched)
            {
                HideSpotlight();
            }
            else if (!cancelled)
            {
                ShowLaunchFailure(selected);
            }
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("SPOTLIGHT-LAUNCH", ex, "Elevated launch failed");
        }
        finally
        {
            if (launchGeneration == _launchGeneration) _launchInFlight = false;
        }
    }

    private void RevealSelected() => Reveal(_viewModel.SelectedResult);

    private void Reveal(SpotlightSearchItem? selected) => RevealAsync(selected).SafeFireAndForget("SPOTLIGHT-LAUNCH");

    private async Task RevealAsync(SpotlightSearchItem? selected)
    {
        if (selected == null)
        {
            if (!string.IsNullOrWhiteSpace(SearchBox.Text)) PlayShake();
            return;
        }
        if (_launchInFlight || !SpotlightLauncher.CanReveal(selected)) return;

        int launchGeneration = ++_launchGeneration;
        int sessionGeneration = _animationGeneration;
        _launchInFlight = true;
        try
        {
            bool revealed = await Task.Run(() => _launcher.TryRevealInExplorer(selected), CancellationToken.None);
            if (!CanCompleteLaunch(launchGeneration, sessionGeneration)) return;
            if (revealed) HideSpotlight();
            else ShowLaunchFailure(selected);
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("SPOTLIGHT-LAUNCH", ex, "Reveal in Explorer failed");
        }
        finally
        {
            if (launchGeneration == _launchGeneration) _launchInFlight = false;
        }
    }

    private bool CanCompleteLaunch(int launchGeneration, int sessionGeneration) =>
        launchGeneration == _launchGeneration
        && sessionGeneration == _animationGeneration
        && IsSpotlightOpen
        && !_isClosing;

    private void InvalidateLaunchAttempt()
    {
        ++_launchGeneration;
        _launchInFlight = false;
    }

    private void CopySelected() => Copy(_viewModel.SelectedResult);

    private void Copy(SpotlightSearchItem? selected)
    {
        string? text = selected == null ? null : SpotlightLauncher.GetCopyableText(selected);
        if (text == null) return;
        if (TryCopyToClipboard(text)) HideSpotlight();
    }

    private static bool TryCopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetDataObject(text);
            return true;
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("SPOTLIGHT-COPY", ex, "Clipboard write failed");
            return false;
        }
    }

    private void ShowLaunchFailure(SpotlightSearchItem item)
    {
        ClearLaunchFailure();
        // The target is stale (moved or uninstalled); keep Enter useful by
        _viewModel.RemoveResult(item);
        ShowSpotlightMessage(Loc.Get("spotlight.launchFailed", new SpotlightResultPresentation(item).DisplayTitle));
    }

    private void ShowSpotlightMessage(string message)
    {
        ClearLaunchFailure();
        FailureText.Text = message;
        FailureBar.Visibility = Visibility.Visible;
        PlayShake();
        int generation = ++_failureGeneration;
        var timer = new UiScheduledTimer { Interval = FailureDisplayTime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            if (generation != _failureGeneration || !ReferenceEquals(timer, _failureTimer)) return;
            _failureTimer = null;
            FailureBar.Visibility = Visibility.Collapsed;
        };
        _failureTimer = timer;
        timer.Start();
    }

    private void ClearLaunchFailure()
    {
        ++_failureGeneration;
        _failureTimer?.Stop();
        _failureTimer?.Dispose();
        _failureTimer = null;
        if (FailureBar.Visibility != Visibility.Visible) return;
        FailureBar.Visibility = Visibility.Collapsed;
    }

    private void PlayShake()
    {
        if (AnimationConfig.ReduceMotion) return;

        var now = DateTime.UtcNow;
        if (now - _lastShakeAtUtc < ShakeCooldown) return;
        _lastShakeAtUtc = now;

        int shakeGen = ++_shakeGeneration;
        double[] offsets = [0, -10, 8, -5, 2, 0];
        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
        for (int i = 0; i < offsets.Length; i++)
        {
            shake.KeyFrames.Add(new LinearDoubleKeyFrame(
                offsets[i],
                KeyTime.FromPercent(i / (double)(offsets.Length - 1))));
        }
        Timeline.SetDesiredFrameRate(shake, AnimationConfig.TargetFps);
        shake.Completed += (_, _) =>
        {
            if (shakeGen == _shakeGeneration)
            {
                ShellShake.BeginAnimation(TranslateTransform.XProperty, null);
                ShellShake.X = 0;
            }
        };
        ShellShake.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    private void OnResultsPublished()
    {
        SetResultsDimmed(false);
        ScheduleResultArrivals();
        if (_viewModel.SelectedResult != null)
        {
            // Container generation finishes after layout; defer the scroll so a
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_viewModel.SelectedResult != null && ResultsList.IsVisible)
                    ResultsList.ScrollIntoView(_viewModel.SelectedResult);
            });
        }
        // A publish can move the selected row without a SelectionChanged event.
        ScheduleGlideUpdate();
        UpdateAutocomplete();

        if (_pendingLaunchQuery != null
            && _pendingLaunchQuery == SearchBox.Text)
        {
            if (_viewModel.Results.Count > 0)
            {
                _pendingLaunchQuery = null;
                LaunchSelected();
            }
            else if (!_viewModel.IsSearching)
            {
                _pendingLaunchQuery = null;
                PlayShake();
            }
        }
        RefreshStatus();
    }

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ScheduleGlideUpdate();

    private void ScheduleGlideUpdate()
    {
        // A closing shell resizes every frame; recomputing glide geometry per
        if (_glideUpdateQueued || _isClosing) return;
        _glideUpdateQueued = true;
        // Loaded priority runs after the layout pass, when containers have
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _glideUpdateQueued = false;
            if (_isClosing) return;
            UpdateSelectionGlide();
        });
    }

    private void UpdateSelectionGlide()
    {
        if (!EnsureGlideParts()) return;

        SpotlightSearchItem? selected = _viewModel.SelectedResult;
        if (selected == null
            || !ResultsList.IsVisible
            || ResultsList.ItemContainerGenerator.ContainerFromItem(selected) is not ListBoxItem container
            || _selectionGlide!.Parent is not UIElement host)
        {
            HideSelectionGlide();
            return;
        }

        Point position = container.TranslatePoint(new Point(0, 0), host);
        double width = container.ActualWidth;
        double height = container.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            HideSelectionGlide();
            return;
        }

        _selectionGlide.Width = width;
        _selectionGlide.Height = height;
        _glideTransform!.X = position.X;

        if (!_glideVisible || IsFilePreviewOpen || AnimationConfig.ReduceMotion)
        {
            Motion.Stop(_glideTransform, TranslateTransform.YProperty, position.Y);
            Motion.Stop(_selectionGlide, OpacityProperty, 1);
        }
        else if (Math.Abs(position.Y - _glideTargetY) > 0.1)
        {
            // Layout can report the same destination repeatedly while the shell resizes.
            Motion.To(_glideTransform, TranslateTransform.YProperty, position.Y, Motion.Shift);
        }
        _glideTargetY = position.Y;
        _glideVisible = true;
    }

    private void HideSelectionGlide() => ResetSelectionGlide();

    private void ResetSelectionGlide()
    {
        _glideVisible = false;
        _glideTargetY = double.NaN;
        if (_selectionGlide == null) return;
        Motion.Stop(_selectionGlide, OpacityProperty, 0);
        if (_glideTransform != null) Motion.Stop(_glideTransform, TranslateTransform.YProperty);
    }

    private bool EnsureGlideParts()
    {
        if (_selectionGlide != null && _glideTransform != null) return true;
        ResultsList.ApplyTemplate();
        _selectionGlide = ResultsList.Template.FindName("SelectionGlide", ResultsList)
            as System.Windows.Controls.Border;
        _glideTransform = ResultsList.Template.FindName("SelectionGlideTransform", ResultsList)
            as TranslateTransform;
        return _selectionGlide != null && _glideTransform != null;
    }

    private void SetResultsDimmed(bool dimmed, bool animate = true)
    {
        if (_resultsDimmed == dimmed) return;
        _resultsDimmed = dimmed;
        double target = dimmed ? StaleResultsOpacity : 1.0;
        if (!animate || AnimationConfig.ReduceMotion)
        {
            Motion.Stop(ResultsList, OpacityProperty, target);
            return;
        }

        Motion.To(ResultsList, OpacityProperty, target, Motion.Glide);
    }

    private void UpdateAutocomplete()
    {
        if (_aiMode) { AutocompleteText.Visibility = Visibility.Collapsed; return; }
        string query = SearchBox.Text;
        string? title = _viewModel.Results.Count > 0 ? new SpotlightResultPresentation(_viewModel.Results[0]).DisplayTitle : null;
        if (string.IsNullOrEmpty(query)
            || title == null
            || title.Length <= query.Length
            || !title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
        {
            AutocompleteText.Visibility = Visibility.Collapsed;
            return;
        }

        // The transparent prefix mirrors what the TextBox displays so the dim
        AutocompleteTypedRun.Text = query;
        AutocompleteSuffixRun.Text = title.Substring(query.Length);
        AutocompleteText.Visibility = Visibility.Visible;
    }

    private void RefreshStatus()
    {
        if (_aiMode) { RefreshAiPanel(); return; }
        // Keep the current content intact until the closing morph has faded it out.
        if (_isClosing) return;
        // Instant and deferred providers publish separately. Keep the current
        // height until the query completes instead of shrinking to partial rows.
        if (_viewModel.IsSearching && _contentShown && !_entranceActive && !_searchHeightHeld)
        {
            double height = ContentRegion.ActualHeight;
            if (height > 0)
            {
                ++_contentHeightAnimationVersion;
                ContentRegion.BeginAnimation(HeightProperty, null);
                ContentRegion.Height = height;
                ContentRegion.ClipToBounds = true;
                _searchHeightHeld = true;
                _contentHeightTarget = double.NaN;
            }
        }
        int resultCount = _viewModel.Results.Count;
        bool hasQuery = !string.IsNullOrWhiteSpace(SearchBox.Text);
        bool hasResults = resultCount > 0;
        PartialSearchHint.Text = Loc.Get("spotlight.partial.hint");
        PartialSearchHint.Visibility = hasResults && _viewModel.IsFileSearchPartial && !_viewModel.IsSearching ? Visibility.Visible : Visibility.Collapsed;
        // Cancellation precedes the input debounce. Keep the existing loading
        // presentation alive until the replacement query starts.
        bool searchPending = _viewModel.IsSearching || _searchInputPending;

        // "Searching\u2026" only earns its panel after a grace period; fast queries
        bool searchingEligible = hasQuery && !hasResults && searchPending;
        UpdateSearchingGrace(searchingEligible);
        bool showSearching = searchingEligible && _searchingPanelArmed;
        // Preserve an existing empty/unavailable message through a short search.
        // Previously each keystroke collapsed it, then restored the same message.
        bool retainStatus = searchingEligible && !showSearching
            && StatusPanel.Visibility == Visibility.Visible;
        bool showStatus = retainStatus || showSearching
                          || (hasQuery && !hasResults && !searchPending
                              && (_viewModel.IsWindowsSearchUnavailable || _viewModel.HasNoResults));
        bool isSearchingInFlight = hasQuery && searchPending && _contentShown;
        // Standing in for the Start menu, an empty Spotlight shows the app grid and background apps.
        bool showHome = !hasQuery && _settings.SpotlightReplacesStart && HomePanel.HasContent;
        bool showContent = hasResults || showStatus || isSearchingInFlight || showHome;

        // Children first: the reveal/resize animations below measure the
        // Quick actions for a result take the panel's place; the home grid steps back for them too.
        HomePanel.Visibility = showHome && !_quickActionsOpen ? Visibility.Visible : Visibility.Collapsed;
        if (!_quickActionsOpen) ResultsList.Visibility = !showHome && (hasResults || (isSearchingInFlight && !showStatus)) ? Visibility.Visible : Visibility.Collapsed;
        StatusPanel.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        if (showStatus && !retainStatus)
        {
            string status;
            if (showSearching)
            {
                status = "searching";
            }
            else if (_viewModel.IsFileSearchPartial)
            {
                status = "partial";
            }
            else if (_viewModel.IsWindowsSearchUnavailable)
            {
                status = "unavailable";
            }
            else
            {
                status = "noResults";
            }

            bool isWarning = status == "unavailable";
            StatusWarningIcon.Visibility = isWarning ? Visibility.Visible : Visibility.Collapsed;
            StatusGlyph.Visibility = isWarning || showSearching ? Visibility.Collapsed : Visibility.Visible;
            StatusGlyph.Text = "\uE721";
            StatusTitle.Text = Loc.Get($"spotlight.{status}");
            StatusHint.Text = Loc.Get($"spotlight.{status}.hint");
        }
        _searchMotion.SetActive(showSearching || (retainStatus && _searchMotion.Active));

        bool contentWasShown = _contentShown;
        SetContentShown(showContent);
        // A result-count change while the panel is open resizes it smoothly.
        if (showContent && contentWasShown) ScheduleContentResize();
        SetEscBadgeVisible(!showContent);
    }

    private void ScheduleStatusRefresh()
    {
        if (_statusRefreshQueued || Dispatcher.HasShutdownStarted) return;
        _statusRefreshQueued = true;

        // Loaded runs after the current collection notification and its queued
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _statusRefreshQueued = false;
            if (!Dispatcher.HasShutdownStarted) RefreshStatus();
        });
    }

    private void SetContentShown(bool shown)
    {
        if (_entranceActive)
        {
            _pendingContentReveal = shown;
            // A late first batch can draw inside the opening shell as soon as there is room.
            if (_morphOpenHeight > 0 && !_entranceContentReserved && !_contentShown)
                ContentRegion.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (shown && !_entranceContentReserved && _viewModel.Results.Count > 0 && _openingMorphHeightTarget > 0 &&
                Motion.IsRunning(Shell, HeightProperty))
            {
                double neededHeight = _morphOpenHeight + MeasureTargetContentHeight();
                if (neededHeight > _openingMorphHeightTarget + 1)
                {
                    _openingMorphHeightTarget = neededHeight;
                    Motion.To(Shell, HeightProperty, neededHeight, Motion.MorphOpen);
                }
            }
            return;
        }
        if (_contentShown == shown) return;
        _contentShown = shown;
        _searchHeightHeld = false;
        _contentHeightTarget = double.NaN;
        ++_contentHeightAnimationVersion;
        int generation = ++_contentSizeGeneration;

        if (AnimationConfig.ReduceMotion || (!shown && (!IsSpotlightOpen || _isClosing)))
        {
            ResetContentRegionToAuto(shown ? Visibility.Visible : Visibility.Collapsed, resetWidth: false);
            return;
        }

        if (shown)
        {
            if (!_aiMode && ResultsList.Visibility == Visibility.Visible && _viewModel.Results.Count > 0)
            {
                // Publish the first result at full layout size in the same turn as the data.
                // Only the ink in the new rows drifts into its final slot.
                ResetContentRegionToAuto(Visibility.Visible, resetWidth: false);
                return;
            }
            // Mid-collapse re-shows continue from the current visual height.
            double from = ContentRegion.Visibility != Visibility.Collapsed
                ? ContentRegion.ActualHeight
                : 0;
            ContentRegion.Visibility = Visibility.Visible;
            ContentRegion.BeginAnimation(HeightProperty, null);
            ContentRegion.Height = double.NaN;
            InvalidateMeasureRecursive(ContentRegion);
            ContentRegion.Measure(new Size(Math.Max(1, Shell.ActualWidth), double.PositiveInfinity));
            double targetHeight = ContentRegion.DesiredSize.Height;
            ContentRegion.Height = from;
            BeginContentHeightAnimation(from, targetHeight, generation);
            if (from < 1)
            {
                PlayContentReveal();
            }
            else
            {
                var ease = CreateContentResizeEase();
                ContentRegion.BeginAnimation(OpacityProperty,
                    CreateAnimation(ContentRegion.Opacity, 1, TimeSpan.FromMilliseconds(180), ease));
                ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty,
                    CreateAnimation(ContentRegionTranslate.Y, 0, TimeSpan.FromMilliseconds(200), ease));
            }
        }
        else
        {
            ContentRegion.ClipToBounds = true;
            var contractEase = CreateContentContractEase();
            var collapse = CreateAnimation(ContentRegion.ActualHeight, 0,
                TimeSpan.FromMilliseconds(240),
                contractEase);
            var fadeOut = CreateAnimation(ContentRegion.Opacity, 0,
                TimeSpan.FromMilliseconds(180),
                contractEase);
            var slideUp = CreateAnimation(ContentRegionTranslate.Y, -6,
                TimeSpan.FromMilliseconds(220),
                contractEase);
            collapse.Completed += (_, _) =>
            {
                if (generation != _contentSizeGeneration) return;
                ResetContentRegionToAuto(Visibility.Collapsed, resetWidth: false);
            };
            ContentRegion.BeginAnimation(OpacityProperty, fadeOut);
            ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty, slideUp);
            ContentRegion.BeginAnimation(HeightProperty, collapse);
        }
    }

    private void PrepareEntranceContentReservation()
    {
        if (!_entranceActive || !_pendingContentReveal || _contentShown)
            return;

        // A restored instant query can already have results before the fresh
        ContentRegion.BeginAnimation(WidthProperty, null);
        ContentRegion.BeginAnimation(HeightProperty, null);
        ContentRegion.BeginAnimation(OpacityProperty, null);
        ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ContentRegion.Width = double.NaN;
        ContentRegion.Height = double.NaN;
        ContentRegion.HorizontalAlignment = HorizontalAlignment.Stretch;
        ContentRegion.ClipToBounds = false;
        ContentRegion.Opacity = 0;
        ContentRegionTranslate.Y = -6;
        ContentRegion.Visibility = Visibility.Visible;
        ContentRegion.UpdateLayout();

        double reservedWidth = ContentRegion.ActualWidth;
        double reservedHeight = ContentRegion.ActualHeight;
        if (!double.IsFinite(reservedWidth) || reservedWidth <= 0
            || !double.IsFinite(reservedHeight) || reservedHeight <= 0)
        {
            ContentRegion.Opacity = 1;
            ContentRegionTranslate.Y = 0;
            ContentRegion.Visibility = Visibility.Collapsed;
            return;
        }

        ++_contentSizeGeneration;
        _entranceContentReserved = true;
        ContentRegion.Width = reservedWidth;
        ContentRegion.Height = reservedHeight;
        ContentRegion.HorizontalAlignment = HorizontalAlignment.Left;
        ContentRegion.ClipToBounds = true;
        // The outer ShellContent fade reveals this reserved layout during morph.
        ContentRegion.Opacity = 1;
        ContentRegionTranslate.Y = 0;
        ContentRegion.Visibility = Visibility.Visible;

        RuntimeLog.Debug(
            "SPOTLIGHT-MORPH",
            $"Entrance content reserve: {reservedWidth:F1}x{reservedHeight:F1}, " +
            $"sourcePending={_pendingContentReveal}, gen={_animationGeneration}");
    }

    private bool RevealEntranceContentReservation()
    {
        if (!_entranceContentReserved) return false;
        bool alreadyVisible = ContentRegion.Visibility == Visibility.Visible;

        double reservedHeight = ContentRegion.Height;
        if (!double.IsFinite(reservedHeight) || reservedHeight <= 0)
            reservedHeight = Math.Max(1, ContentRegion.ActualHeight);
        double landedShellHeight = Math.Max(1, Shell.ActualHeight);

        _entranceContentReserved = false;
        _contentShown = true;
        int generation = ++_contentSizeGeneration;

        // Make the frozen region renderable while it is still transparent,
        Shell.Height = landedShellHeight;
        ContentRegion.BeginAnimation(WidthProperty, null);
        ContentRegion.BeginAnimation(HeightProperty, null);
        ContentRegion.BeginAnimation(OpacityProperty, null);
        ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ContentRegion.Opacity = alreadyVisible ? 1 : 0;
        ContentRegionTranslate.Y = alreadyVisible ? 0 : -6;
        ContentRegion.Visibility = Visibility.Visible;
        ContentRegion.Width = double.NaN;
        ContentRegion.Height = double.NaN;
        ContentRegion.HorizontalAlignment = HorizontalAlignment.Stretch;
        ContentRegion.ClipToBounds = true;
        double availableWidth = Math.Max(1, Shell.ActualWidth
            - Shell.BorderThickness.Left - Shell.BorderThickness.Right);
        InvalidateMeasureRecursive(ContentRegion);
        ContentRegion.Measure(new Size(availableWidth, double.PositiveInfinity));
        double naturalHeight = ContentRegion.DesiredSize.Height;
        if (!double.IsFinite(naturalHeight) || naturalHeight <= 0)
            naturalHeight = reservedHeight;

        // Restore the reservation before releasing the shell back to auto
        ContentRegion.Height = reservedHeight;
        ContentRegion.UpdateLayout();
        Shell.Height = double.NaN;
        if (Math.Abs(naturalHeight - reservedHeight) <= 1)
        {
            ContentRegion.Height = double.NaN;
            ContentRegion.ClipToBounds = false;
        }
        else
        {
            BeginContentHeightAnimation(reservedHeight, naturalHeight, generation);
        }

        if (!alreadyVisible) PlayContentReveal();
        ScheduleGlideUpdate();
        return true;
    }

    private void ClearEntranceContentReservation()
    {
        if (!_entranceContentReserved) return;

        _entranceContentReserved = false;
        int generation = ++_contentSizeGeneration;
        double from = ContentRegion.Height;
        if (!double.IsFinite(from) || from <= 0)
            from = Math.Max(1, ContentRegion.ActualHeight);

        // The query may have been cleared while the reserved entrance was in
        ContentRegion.Visibility = Visibility.Hidden;
        ContentRegion.ClipToBounds = true;
        if (!IsSpotlightOpen || AnimationConfig.ReduceMotion)
        {
            ResetContentRegionToAuto(Visibility.Collapsed, resetWidth: true);
            return;
        }

        var collapse = CreateAnimation(from, 0, TimeSpan.FromMilliseconds(240),
            CreateContentContractEase());
        collapse.Completed += (_, _) =>
        {
            if (generation != _contentSizeGeneration) return;
            ResetContentRegionToAuto(Visibility.Collapsed, resetWidth: true);
        };
        ContentRegion.BeginAnimation(HeightProperty, collapse);
    }

    private void ResetQuickActionsPanelImmediate(double opacity, Visibility? visibility = null)
    {
        Motion.Stop(QuickActionsPanel, OpacityProperty, opacity);
        Motion.Stop(QuickActionsTranslate, TranslateTransform.XProperty, 0);
        Motion.Stop(QuickActionsTranslate, TranslateTransform.YProperty, 0);
        if (visibility.HasValue)
            QuickActionsPanel.Visibility = visibility.Value;
    }

    private void ResetResultsListImmediate(bool? hitTestVisible = null, Visibility? visibility = null)
    {
        Motion.Stop(ResultsList, OpacityProperty, 1);
        Motion.Stop(ResultsListTranslate, TranslateTransform.XProperty, 0);
        Motion.Stop(ResultsListTranslate, TranslateTransform.YProperty, 0);
        if (hitTestVisible.HasValue)
            ResultsList.IsHitTestVisible = hitTestVisible.Value;
        if (visibility.HasValue)
            ResultsList.Visibility = visibility.Value;
    }

    private void ResetContentRegionToAuto(Visibility visibility, bool resetWidth)
    {
        if (resetWidth)
        {
            ContentRegion.BeginAnimation(WidthProperty, null);
            ContentRegion.Width = double.NaN;
            ContentRegion.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        ContentRegion.BeginAnimation(HeightProperty, null);
        ContentRegion.BeginAnimation(OpacityProperty, null);
        ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ContentRegion.Height = double.NaN;
        ContentRegion.Opacity = 1;
        ContentRegionTranslate.Y = 0;
        ContentRegion.ClipToBounds = false;
        ContentRegion.Visibility = visibility;
    }

    private void ScheduleContentResize()
    {
        if (_contentResizeQueued || _entranceActive) return;
        _contentResizeQueued = true;
        int generation = _contentSizeGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _contentResizeQueued = false;
            if (generation != _contentSizeGeneration || !_contentShown || _entranceActive || _isClosing) return;
            bool searchPending = _viewModel.IsSearching || _searchInputPending;
            // Measure the child without releasing the visible border to Auto:
            // UpdateLayout on the border would snap it before animating back.
            double oldHeight = ContentRegion.ActualHeight;
            double target = MeasureTargetContentHeight();
            if (!double.IsFinite(target)) return;
            // Keep partial results steady, but size a waiting message to its
            // own content instead of retaining an empty results viewport.
            if (searchPending && StatusPanel.Visibility != Visibility.Visible && target <= oldHeight + 1) return;
            if (Math.Abs(target - _contentHeightTarget) < 1)
            {
                if (!searchPending && _searchHeightHeld)
                {
                    _searchHeightHeld = false;
                    if (Math.Abs(target - oldHeight) < 1)
                    {
                        ++_contentHeightAnimationVersion;
                        ContentRegion.BeginAnimation(HeightProperty, null);
                        ContentRegion.Height = double.NaN;
                        ContentRegion.ClipToBounds = false;
                    }
                }
                return;
            }
            _searchHeightHeld = searchPending;
            if (AnimationConfig.ReduceMotion || Math.Abs(target - oldHeight) < 1)
            {
                ++_contentHeightAnimationVersion;
                _contentHeightTarget = target;
                ContentRegion.BeginAnimation(HeightProperty, null);
                ContentRegion.Height = searchPending ? target : double.NaN;
                ContentRegion.ClipToBounds = searchPending;
                return;
            }
            BeginContentHeightAnimation(oldHeight, target, generation);
        });
    }

    private void BeginContentHeightAnimation(double from, double to, int generation)
    {
        long version = ++_contentHeightAnimationVersion;
        // A new query must not cancel a reveal and freeze its intermediate frame.
        _searchHeightHeld = !_aiMode && (_viewModel.IsSearching || _searchInputPending);
        _contentHeightTarget = to;
        ContentRegion.ClipToBounds = true;
        // The lower edge leads; text stays at its natural size as it is revealed.
        var resize = CreateAnimation(from, to, TimeSpan.FromMilliseconds(to >= from ? 310 : 280),
            to >= from ? CreateContentResizeEase() : CreateContentContractEase());
        resize.Completed += (_, _) =>
        {
            if (generation != _contentSizeGeneration || version != _contentHeightAnimationVersion) return;
            // Keep the fully revealed height until deferred providers finish;
            // releasing to Auto earlier can shrink to a partial result batch.
            bool holdHeight = !_aiMode && (_viewModel.IsSearching || _searchInputPending);
            _searchHeightHeld = holdHeight;
            ContentRegion.BeginAnimation(HeightProperty, null);
            ContentRegion.Height = holdHeight ? to : double.NaN;
            ContentRegion.ClipToBounds = holdHeight;
        };
        ContentRegion.BeginAnimation(HeightProperty, resize);
    }

    private void ResetContentRegion()
    {
        ++_contentHeightAnimationVersion;
        _searchHeightHeld = false;
        _contentHeightTarget = double.NaN;
        ++_contentSizeGeneration;
        _contentShown = false;
        _entranceContentReserved = false;
        _contentResizeQueued = false;
        ContentRegion.BeginAnimation(WidthProperty, null);
        ContentRegion.BeginAnimation(HeightProperty, null);
        ContentRegion.BeginAnimation(OpacityProperty, null);
        ContentRegionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ContentRegion.Width = double.NaN;
        ContentRegion.Height = double.NaN;
        ContentRegion.HorizontalAlignment = HorizontalAlignment.Stretch;
        ContentRegion.Opacity = 1;
        ContentRegionTranslate.Y = 0;
        ContentRegion.ClipToBounds = false;
        ContentRegion.Visibility = Visibility.Collapsed;
    }

    private void UpdateSearchingGrace(bool searchingEligible)
    {
        if (!searchingEligible)
        {
            CancelSearchingGrace();
            return;
        }

        if (_searchingPanelArmed || _searchingGraceTimer?.IsEnabled == true) return;
        int generation = ++_searchingGraceGeneration;
        int sessionGeneration = _animationGeneration;
        string query = SearchBox.Text;
        var timer = new UiScheduledTimer { Interval = SearchingPanelGrace };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            if (generation != _searchingGraceGeneration
                || !ReferenceEquals(timer, _searchingGraceTimer))
            {
                return;
            }
            _searchingGraceTimer = null;
            if (sessionGeneration != _animationGeneration
                || !IsSpotlightOpen
                || _isClosing
                || SearchBox.Text != query
                || !_viewModel.IsSearching
                || _viewModel.Results.Count != 0)
            {
                return;
            }
            _searchingPanelArmed = true;
            RefreshStatus();
        };
        _searchingGraceTimer = timer;
        timer.Start();
    }

    private void CancelSearchingGrace()
    {
        ++_searchingGraceGeneration;
        _searchingGraceTimer?.Stop();
        _searchingGraceTimer?.Dispose();
        _searchingGraceTimer = null;
        _searchingPanelArmed = false;
    }

    private void SetEscBadgeVisible(bool visible)
    {
        if (_escBadgeVisible == visible) return;
        _escBadgeVisible = visible;
        double target = visible ? 1 : 0;
        if (AnimationConfig.ReduceMotion)
        {
            EscBadge.BeginAnimation(OpacityProperty, null);
            EscBadge.Opacity = target;
            return;
        }

        var fade = CreateAnimation(EscBadge.Opacity, target, TimeSpan.FromMilliseconds(140),
            new QuadraticEase { EasingMode = EasingMode.EaseOut });
        EscBadge.BeginAnimation(OpacityProperty, fade);
    }

    private static IEasingFunction CreateContentResizeEase() =>
        CubicBezierEase.FromEaseOutCurve(0.22, 0.88, 0.28, 1.0);

    private static IEasingFunction CreateContentContractEase() =>
        CubicBezierEase.FromEaseOutCurve(0.26, 0.82, 0.28, 1.0);

    private void PlayContentReveal()
    {
        Motion.Stop(ContentRegion, OpacityProperty, 1);
        Motion.To(ContentRegionTranslate, TranslateTransform.YProperty, 0, Motion.Shift, from: -4);
    }

    /// <summary>
    /// Always the primary monitor, wherever the mouse is: Spotlight stands in for the Start menu there,
    /// next to the notch it grows out of.
    /// </summary>
    private (double Left, double Top) GetSpotlightTarget()
    {
        // The primary monitor is the one holding the desktop's origin.
        IntPtr monitor = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            Rect workArea = SystemParameters.WorkArea;
            return (workArea.Left + (workArea.Width - Width) / 2.0,
                workArea.Top + Math.Max(72, workArea.Height * 0.18) - Shell.Margin.Top);
        }

        double scale = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0
            ? dpiX / 96.0
            : 1.0;
        int width = (int)Math.Round(Width * scale);
        int left = info.rcWork.Left + (info.rcWork.Right - info.rcWork.Left - width) / 2;
        int top = info.rcWork.Top + Math.Max((int)Math.Round(72 * scale),
            (int)Math.Round((info.rcWork.Bottom - info.rcWork.Top) * 0.18));
        return (left / scale, top / scale - Shell.Margin.Top);
    }

    private Action PrepareEntrance(double finalLeft, double finalTop, int generation)
    {
        if (AnimationConfig.ReduceMotion)
        {
            AnimateGlassReadability(true, animate: false);
            ResetNotchMorphSnapshot();
            Left = finalLeft;
            Top = finalTop;
            Shell.Opacity = 1;
            Shell.Visibility = Visibility.Visible;
            ShellScale.ScaleX = ShellScale.ScaleY = 1;
            ShellCornerRadius = ExpandedCornerRadius;
            ShellTopCornerRadius = ExpandedCornerRadius;
            ShellContent.Opacity = 1;
            ContentTranslate.Y = 0;
            RestoreShadow();
            // Commit the final no-motion frame before handing source visibility
            return () => SetNotchMorphActive(true);
        }

        _entranceActive = true;
        double startLeft = finalLeft;
        double startTop = finalTop;
        var finalShellSize = MeasureEntranceShell();
        double finalShellWidth = finalShellSize.Width;
        double finalShellHeight = finalShellSize.Height;
        double startShellWidth = finalShellWidth * 0.97;
        double startShellHeight = finalShellHeight * 0.82;
        double startTopRadius = 10;
        double startBottomRadius = 10;
        bool morphsFromNotch = TryGetNotchRect(out var notch);
        if (morphsFromNotch)
        {
            startShellWidth = notch.Width;
            startShellHeight = notch.Height;
            startTopRadius = Math.Max(0, notch.TopCornerRadius);
            startBottomRadius = Math.Max(0, notch.BottomCornerRadius);
            startLeft = notch.Left + notch.Width / 2.0 - ActualWidth / 2.0;
            startTop = notch.Top - Shell.Margin.Top;
        }
        bool hasNotchSnapshot = morphsFromNotch
            && !IsLiquidGlassEnabled
            && PrepareNotchMorphSnapshot();

        Shell.RenderTransformOrigin = new Point(0.5, 0.0);
        Shell.CacheMode = null;
        ShellContent.CacheMode = null;
        Shell.Margin = MorphShellMargin;
        Shell.HorizontalAlignment = HorizontalAlignment.Center;
        Shell.VerticalAlignment = VerticalAlignment.Top;
        if (morphsFromNotch)
        {
            SetMorphShadow();
            SolidColorBrush border = EnsureShellBorderBrush();
            border.BeginAnimation(Brush.OpacityProperty, null);
            border.Opacity = 0;
        }
        else
        {
            SetMorphShadow();
        }

        // Seed bases from the first rendered frame. WPF does not apply a new
        Left = startLeft;
        Top = startTop;
        Shell.Opacity = 1;
        // If capture failed, leave the real source unobscured until the render
        Shell.Visibility = !morphsFromNotch || hasNotchSnapshot || IsLiquidGlassEnabled
            ? Visibility.Visible
            : Visibility.Hidden;
        ShellScale.ScaleX = 1;
        ShellScale.ScaleY = 1;
        Shell.Width = startShellWidth;
        Shell.Height = startShellHeight;
        ShellCornerRadius = startBottomRadius;
        ShellTopCornerRadius = startTopRadius;
        if (IsLiquidGlassEnabled)
        {
            NotchMorphSnapshot.Visibility = Visibility.Collapsed;
            NotchMorphSnapshot.Opacity = 0;
            if (ShellLeftEar != null) { ShellLeftEar.Opacity = 0; ShellLeftEar.Visibility = Visibility.Collapsed; }
            if (ShellRightEar != null) { ShellRightEar.Opacity = 0; ShellRightEar.Visibility = Visibility.Collapsed; }
        }
        AttachMorphContent(finalShellWidth, finalShellHeight, startShellHeight);

        var startGeometry = new MorphGeometry(startLeft, startTop, startShellWidth, startShellHeight,
            startBottomRadius, startTopRadius);
        var finalGeometry = new MorphGeometry(finalLeft, finalTop, finalShellWidth, finalShellHeight,
            ExpandedCornerRadius, ExpandedCornerRadius);

        return () =>
        {
            if (generation != _animationGeneration || _isClosing || !IsSpotlightOpen) return;

            AnimateGlassReadability(true);
            if (IsLiquidGlassEnabled)
            {
                CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
                CompositionTarget.Rendering += OnLiquidGlassFrameUpdate;
            }
            _liquidGlass?.SetIdle(false);
            _liquidGlass?.SetAnimating(true);
            Shell.Visibility = Visibility.Visible;
            if (morphsFromNotch)
            {
                AnimateMorphShadow();
            }
            else
            {
                RestoreShadow();
            }

            SpringMorphGeometry(Motion.MorphOpen, startGeometry, default, finalGeometry, () =>
            {
                if (generation != _animationGeneration || _isClosing || !IsSpotlightOpen) return;
                CompleteEntrance(finalLeft, finalTop);
            });
            // The notch has no light outline; the border only belongs to the
            if (morphsFromNotch) AnimateShellBorder(0, 1, MorphDuration);
            if (morphsFromNotch) SetNotchMorphActive(true);
        };
    }

    private void ReverseExitToEntrance()
    {
        int generation = ++_animationGeneration;
        MorphSnapshot current = FreezeCurrentMorphState();
        var target = GetSpotlightTarget();

        // PlayExit froze the results region into a fixed clipped box (and
        if (!_entranceContentReserved)
        {
            ++_contentSizeGeneration;
            ContentRegion.BeginAnimation(HeightProperty, null);
            ContentRegion.Width = double.NaN;
            ContentRegion.Height = double.NaN;
            ContentRegion.HorizontalAlignment = HorizontalAlignment.Stretch;
            ContentRegion.ClipToBounds = false;
            if (_contentShown) ContentRegion.Visibility = Visibility.Visible;
        }

        // Measure the expanded auto-height without exposing an intermediate
        Shell.Width = double.NaN;
        Shell.Height = double.NaN;
        Size finalSize = MeasureEntranceShell();

        _isClosing = false;
        _entranceActive = true;
        _lastDismissedQuery = null;
        SearchBox.IsEnabled = true;
        SetResultsDimmed(false, animate: false);
        ApplyLiquidGlassSkin();
        UpdateAiAmbientGlow(_aiMode);
        AnimateGlassReadability(true);
        _liquidGlass?.SetAnimating(true);

        Shell.RenderTransformOrigin = new Point(0.5, 0.0);
        Shell.CacheMode = null;
        ShellContent.CacheMode = null;
        Shell.Margin = MorphShellMargin;
        Shell.HorizontalAlignment = HorizontalAlignment.Center;
        Shell.VerticalAlignment = VerticalAlignment.Top;
        ResetNotchMorphSnapshot();
        AnimateMorphShadow();

        // Keep the exact interrupted presentation as the base until the first
        Left = current.Left;
        Top = current.Top;
        Shell.Opacity = current.ShellOpacity;
        Shell.Visibility = Visibility.Visible;
        ShellScale.ScaleX = ShellScale.ScaleY = 1;
        Shell.Width = current.Width;
        Shell.Height = current.Height;
        ShellCornerRadius = current.CornerRadius;
        ShellTopCornerRadius = current.TopCornerRadius;
        ShellContent.Opacity = current.ContentOpacity;
        double currentEarOpacity = ShellLeftEar?.Opacity ?? 0;
        AnimateMorphEars(currentEarOpacity, 0, TimeSpan.FromMilliseconds(200), TimeSpan.Zero);
        AttachMorphContent(finalSize.Width, finalSize.Height,
            current.MorphClosedHeight > 0 ? current.MorphClosedHeight : current.Height);
        var shellReveal = CreateAnimation(current.ShellOpacity, 1,
            MorphDuration, CreateMorphEase(), synchronizedMorph: true);

        // Turning round keeps the speed the shell had on its way into the notch, so it swings back out
        // instead of stopping dead and starting again.
        SpringMorphGeometry(Motion.MorphOpen, current.Geometry, current.Momentum,
            new MorphGeometry(target.Left, target.Top, finalSize.Width, finalSize.Height,
                ExpandedCornerRadius, ExpandedCornerRadius), () =>
            {
                if (generation != _animationGeneration || _isClosing || !IsSpotlightOpen) return;
                CompleteEntrance(target.Left, target.Top);
            });
        Shell.BeginAnimation(OpacityProperty, shellReveal);
        AnimateShellBorder(current.BorderOpacity, 1, MorphDuration);
        SetNotchMorphActive(true);

        string query = SearchBox.Text;
        if (!_aiMode && !string.IsNullOrWhiteSpace(query)) _ = _viewModel.SearchAsync(query);
        FocusSearchBox(generation);
    }

    // The resting search surface remains 720 DIPs wide inside the wider HWND.
    // Explicit morph widths need the full canvas, including the 920-DIP tray.
    private static readonly Thickness RestingShellMargin = new(124, 16, 124, 0);
    private static readonly Thickness MorphShellMargin = new(24, 16, 24, 0);

    private Size MeasureEntranceShell()
    {
        RestoreShellContentLayout();
        Shell.Margin = RestingShellMargin;
        // Include the resting border in the target and keep it during the morph.
        // Adding it only at handoff grows the auto-height shell by two DIPs.
        Shell.BorderThickness = new Thickness(IsLiquidGlassEnabled ? 0 : 1);
        // ActualSize can still describe the final notch-sized frame when a
        double width = SpotlightLayoutMetrics.ResolveMeasureWidth(ActualWidth, Width);

        Shell.Measure(new Size(width, double.PositiveInfinity));
        var size = SpotlightLayoutMetrics.CalculateEntranceSize(
            width, Shell.DesiredSize.Height, Shell.ActualHeight, Shell.Margin);

        RuntimeLog.Debug(
            "SPOTLIGHT-MORPH",
            $"Entrance measure: target={size.Width:F1}x{size.Height:F1}, actual={Shell.ActualWidth:F1}x{Shell.ActualHeight:F1}, gen={_animationGeneration}");
        return size;
    }

    private void PlayExit(int generation)
    {
        if (_settings.EnableDynamicIslandMode)
        {
            // Spotlight's decorative rims do not belong to the destination pill.
            // The shell border fade alone does not affect these separate layers.
            SetOpticalRimVisibility(Visibility.Collapsed);
            AiGlowBorder.BeginAnimation(OpacityProperty, null);
            AiGlowEffect.BeginAnimation(DropShadowEffect.BlurRadiusProperty, null);
            AiGlowBorder.Opacity = 0;
            AiGlowBorder.Visibility = Visibility.Collapsed;
        }
        AnimateGlassReadability(false);
        if (IsLiquidGlassEnabled && GlassMaterialClipHost.Visibility == Visibility.Visible)
        {
            // The temporary opening fallback must never travel back to the
            // notch as an opaque panel if the first glass frame was delayed.
            Shell.Background = Brushes.Transparent;
            CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
            CompositionTarget.Rendering += OnLiquidGlassFrameUpdate;
        }
        UpdateGlassCaptureExtent();
        _liquidGlass?.SetIdle(false);
        _liquidGlass?.SetAnimating(true);
        if (AnimationConfig.ReduceMotion)
        {
            CompleteHide();
            return;
        }

        if (!TryGetNotchRect(out var notch))
        {
            double fromOpacity = Math.Clamp(Shell.Opacity, 0, 1);
            Shell.Opacity = fromOpacity;
            var fade = CreateAnimation(fromOpacity, 0, TimeSpan.FromMilliseconds(120),
                new QuadraticEase { EasingMode = EasingMode.EaseIn });
            fade.Completed += (_, _) =>
            {
                if (generation == _animationGeneration) CompleteHide();
            };
            Shell.BeginAnimation(OpacityProperty, fade);
            return;
        }

        MorphSnapshot current = FreezeCurrentMorphState();
        var morphEase = CreateMorphEase();
        Shell.RenderTransformOrigin = new Point(0.5, 0.0);
        Shell.CacheMode = null;
        ShellContent.CacheMode = null;
        Shell.Margin = MorphShellMargin;
        Shell.HorizontalAlignment = HorizontalAlignment.Center;
        Shell.VerticalAlignment = VerticalAlignment.Top;
        AnimateMorphShadow();

        double targetWidth = Math.Max(1, notch.Width);
        double targetHeight = Math.Max(1, notch.Height);
        double targetBottomRadius = Math.Max(0, notch.BottomCornerRadius);
        double targetTopRadius = Math.Max(0, notch.TopCornerRadius);
        double targetLeft = notch.Left + notch.Width / 2.0 - ActualWidth / 2.0;
        double targetTop = notch.Top - Shell.Margin.Top;

        // Preserve the live presentation as the replacement clock's base. The
        Left = current.Left;
        Top = current.Top;
        ShellScale.ScaleX = 1;
        ShellScale.ScaleY = 1;
        Shell.Opacity = current.ShellOpacity;
        Shell.Width = current.Width;
        Shell.Height = current.Height;
        ShellCornerRadius = current.CornerRadius;
        ShellTopCornerRadius = current.TopCornerRadius;
        Shell.BorderThickness = new Thickness(0);
        AttachMorphContent(current.MorphOpenWidth > 0 ? current.MorphOpenWidth : current.Width,
            current.MorphOpenHeight > 0 ? current.MorphOpenHeight : current.Height, targetHeight);

        bool hadVisibleContent = ContentRegion.Visibility == Visibility.Visible;
        if (hadVisibleContent)
        {
            ++_contentSizeGeneration;
            ContentRegion.BeginAnimation(HeightProperty, null);
            ContentRegion.Width = Math.Max(1, ContentRegion.ActualWidth);
            ContentRegion.Height = Math.Max(1, ContentRegion.ActualHeight);
            ContentRegion.HorizontalAlignment = HorizontalAlignment.Left;
            ContentRegion.ClipToBounds = true;
        }

        var shellNormalize = CreateAnimation(current.ShellOpacity, 1,
            MorphDuration, morphEase, synchronizedMorph: true);
        // An exit that interrupts the opening carries the opening's speed and bends it round into the notch.
        SpringMorphGeometry(Motion.MorphClose, current.Geometry, current.Momentum,
            new MorphGeometry(targetLeft, targetTop, targetWidth, targetHeight, targetBottomRadius, targetTopRadius),
            () =>
            {
                if (generation == _animationGeneration) BeginReturnHandoff(generation);
            });
        Shell.BeginAnimation(OpacityProperty, shellNormalize);
        // Shed the outline early to match the notch at handoff.
        AnimateShellBorder(current.BorderOpacity, 0, TimeSpan.FromMilliseconds(200));

        if (!IsLiquidGlassEnabled && targetTopRadius == 0)
            AnimateMorphEars(0, 1, TimeSpan.FromMilliseconds(260), TimeSpan.FromMilliseconds(260));
        else
            AnimateMorphEars(0, 0, TimeSpan.Zero, TimeSpan.Zero);
    }

    private void BeginReturnHandoff(int generation)
    {
        if (generation != _animationGeneration || !IsSpotlightOpen) return;
        var handoffDuration = TimeSpan.FromMilliseconds(500);
        FreezeCurrentMorphState();

        if (IsLiquidGlassEnabled && GlassMaterialClipHost.Visibility == Visibility.Visible)
        {
            // Readability dimming belongs only to the open Spotlight. Retire
            // its clock before revealing notch content underneath this shell.
            AnimateGlassReadability(false, animate: false);
            Shell.Background = Brushes.Transparent;
        }

        // Retire the morph shell in the same dispatcher turn that restores the notch.
        Shell.Opacity = 0;
        // ClearMorphAnimations restored the border's base opacity; the shell
        if (_shellBorderBrush != null) _shellBorderBrush.Opacity = 0;
        GetMorphHost()?.BeginSpotlightReturnHandoff(handoffDuration);

        ShellContent.CacheMode = null;
        ShellContent.Effect = null;
        // The search content has already faded out. Keep its base transparent
        // while retiring clocks so it cannot flash back during the handoff.
        ShellContent.Opacity = 0;
        // Keep the session guard until the content reveal finishes, with the
        // Spotlight material already invisible instead of crossfading two lenses.
        var handoffFade = CreateAnimation(0, 0, handoffDuration,
            new CubicEase { EasingMode = EasingMode.EaseIn }, synchronizedMorph: true);
        handoffFade.Completed += (_, _) =>
        {
            if (generation == _animationGeneration) CompleteHide();
        };
        Shell.BeginAnimation(OpacityProperty, handoffFade);
    }

    private void CompleteEntrance(double finalLeft, double finalTop)
    {
        ClearMorphAnimations();
        ResetNotchMorphSnapshot();
        Left = finalLeft;
        Top = finalTop;
        Shell.Opacity = 1;
        Shell.Visibility = Visibility.Visible;
        ShellScale.ScaleX = ShellScale.ScaleY = 1;
        Shell.Width = double.NaN;
        Shell.Height = double.NaN;
        ShellCornerRadius = ExpandedCornerRadius;
        ShellTopCornerRadius = ExpandedCornerRadius;
        // Glass already draws its own optical rims. Adding a layout border at
        // handoff shifts the backdrop by one DIP and changes the lens size.
        Shell.BorderThickness = new Thickness(IsLiquidGlassEnabled ? 0 : 1);
        if (_shellBorderBrush != null) _shellBorderBrush.Opacity = 1;
        AnimateMorphEars(0, 0, TimeSpan.Zero, TimeSpan.Zero);
        ShellContent.Opacity = 1;
        ContentTranslate.Y = 0;
        Shell.CacheMode = null;
        ShellContent.CacheMode = null;
        ShellContent.Effect = null;
        Shell.Effect = null;
        RestoreShellContentLayout();
        Shell.Margin = RestingShellMargin;
        Shell.HorizontalAlignment = HorizontalAlignment.Stretch;
        // Top-aligned auto-height: the shell hugs its content inside the
        Shell.VerticalAlignment = VerticalAlignment.Top;
        Shell.RenderTransformOrigin = new Point(0.5, 0.5);
        RestoreShadow();
        _liquidGlass?.SetAnimating(false);
        _liquidGlass?.SetIdle(true);
        UpdateGlassClip();

        // Results that arrived mid-morph waited for the shell to land. A
        _entranceActive = false;
        if (_pendingContentReveal)
        {
            _pendingContentReveal = false;
            if (!RevealEntranceContentReservation())
            {
                _contentShown = ContentRegion.IsVisible;
                if (_contentShown) ScheduleContentResize();
                else SetContentShown(true);
            }
        }
        else
        {
            ClearEntranceContentReservation();
        }
    }

    private void CompleteHide()
    {
        IsFilePreviewOpen = false;
        // Set base values to 0 before removing animation clocks. A completed
        CancelPendingFreshEntrance();
        Shell.Opacity = 0;
        NotchMorphSnapshot.Opacity = 0;
        ClearMorphAnimations();
        _liquidGlass?.ClearLiveRegion();
        RetainGlassForReopen();
        CompositionTarget.Rendering -= OnLiquidGlassFrameUpdate;
        _pendingLaunchQuery = null;
        ClearLaunchFailure();
        SetResultsDimmed(false, animate: false);
        UpdateSearchingGrace(false);
        _searchMotion.SetActive(false);
        ResetSelectionGlide();
        _publishedResultIds.Clear();
        SearchBox.Text = string.Empty;
        _viewModel.Reset();
        ResetContentRegion();
        SearchBox.IsEnabled = true;
        _isClosing = false;
        ResetMorphVisuals();
        ParkWindow();
        ReleaseMorphSession();
        if (_pendingTodo is { } todo)
        {
            _pendingTodo = null;
            GetMorphHost()?.AddPiTodoAsync(todo).SafeFireAndForget("PI-TODO");
        }
        ScheduleAiTranscriptRelease();
    }

    private void ResetMorphVisuals()
    {
        AnimateGlassReadability(false, animate: false);
        CancelPendingFreshEntrance();
        _entranceActive = false;
        _pendingContentReveal = false;
        ClearMorphAnimations();
        ResetNotchMorphSnapshot();
        Shell.Effect = null;
        Shell.CacheMode = null;
        ShellContent.CacheMode = null;
        ShellContent.Effect = null;
        RestoreShellContentLayout();
        Shell.Margin = RestingShellMargin;
        Shell.HorizontalAlignment = HorizontalAlignment.Stretch;
        Shell.VerticalAlignment = VerticalAlignment.Top;
        Shell.Visibility = Visibility.Hidden;
        Shell.RenderTransformOrigin = new Point(0.5, 0.0);
        Shell.Opacity = 0;
        ShellScale.ScaleX = ShellScale.ScaleY = 1;
        ShellShake.X = 0;
        Shell.Width = double.NaN;
        Shell.Height = double.NaN;
        ShellCornerRadius = ExpandedCornerRadius;
        ShellTopCornerRadius = ExpandedCornerRadius;
        if (_shellBorderBrush != null) _shellBorderBrush.Opacity = 1;
        ShellContent.Opacity = 1;
        ContentTranslate.Y = 0;
    }

    private void RestoreShellContentLayout()
    {
        // PlayExit freezes the content width to avoid reflow inside the shrinking shell.
        // Release that reservation before measuring or presenting an open window again.
        _morphOpenWidth = _morphOpenHeight = _morphClosedHeight = _openingMorphHeightTarget = 0;
        MorphContentScale.ScaleX = MorphContentScale.ScaleY = 1;
        ShellContent.Width = double.NaN;
        ShellContent.MinHeight = 0;
        ShellContent.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    private void AttachMorphContent(double openWidth, double openHeight, double closedHeight)
    {
        _morphOpenWidth = openWidth;
        _morphOpenHeight = openHeight;
        _morphClosedHeight = closedHeight;
        ShellContent.Width = Math.Max(1, openWidth - Shell.BorderThickness.Left - Shell.BorderThickness.Right);
        ShellContent.MinHeight = Math.Max(0, openHeight - Shell.BorderThickness.Top - Shell.BorderThickness.Bottom);
        ShellContent.HorizontalAlignment = HorizontalAlignment.Center;
        ShellContent.Effect = null;
        ContentTranslate.Y = 0;
        UpdateMorphContent();
    }

    private void UpdateMorphContent()
    {
        if (_morphOpenHeight <= 0 || !double.IsFinite(Shell.Width) || !double.IsFinite(Shell.Height)) return;
        var border = Shell.BorderThickness;
        MorphContentScale.ScaleX = Math.Clamp((Shell.Width - border.Left - border.Right) / ShellContent.Width, 0.04, 1.3);
        MorphContentScale.ScaleY = Math.Clamp((Shell.Height - border.Top - border.Bottom) /
            Math.Max(1, ShellContent.MinHeight), 0.04, _morphClosedHeight > _morphOpenHeight ? 1.3 : 1);
        double span = _morphOpenHeight - _morphClosedHeight;
        double progress = Math.Abs(span) >= 1
            ? (Shell.Height - _morphClosedHeight) / span
            : 1;
        ShellContent.Opacity = Math.Clamp((progress - 0.08) * 2.2, 0, 1);
        if (NotchMorphSnapshot.Visibility == Visibility.Visible)
            NotchMorphSnapshot.Opacity = Math.Clamp(1 - 4 * progress, 0, 1);
    }

    private bool PrepareNotchMorphSnapshot()
    {
        ResetNotchMorphSnapshot();
        if (IsLiquidGlassEnabled) return false;
        ISpotlightMorphHost? morphHost = GetMorphHost();
        if (morphHost == null) return false;

        ImageSource? source = morphHost.CaptureSpotlightMorphVisual();
        if (source == null) return false;

        NotchMorphSnapshotBrush.ImageSource = source;
        // The rounded Border is the animated viewport. Keep the bitmap at its
        NotchMorphSnapshot.Width = double.NaN;
        NotchMorphSnapshot.Height = double.NaN;
        // The source must already be visible before the first composition.
        NotchMorphSnapshot.Opacity = 1;
        NotchMorphSnapshot.Visibility = Visibility.Visible;
        return true;
    }

    private void ResetNotchMorphSnapshot()
    {
        NotchMorphSnapshot.BeginAnimation(OpacityProperty, null);
        NotchMorphSnapshot.BeginAnimation(WidthProperty, null);
        NotchMorphSnapshot.BeginAnimation(HeightProperty, null);
        NotchMorphSnapshot.Opacity = 0;
        NotchMorphSnapshotBrush.ImageSource = null;
        NotchMorphSnapshot.Width = double.NaN;
        NotchMorphSnapshot.Height = double.NaN;
    }

    private MorphSnapshot FreezeCurrentMorphState()
    {
        var shadow = Shell.Effect as DropShadowEffect;
        double presentedWidth = Shell.Width;
        if (!double.IsFinite(presentedWidth) || presentedWidth <= 0)
            presentedWidth = Math.Max(1, Shell.ActualWidth);
        double presentedHeight = Shell.Height;
        if (!double.IsFinite(presentedHeight) || presentedHeight <= 0)
            presentedHeight = Math.Max(1, Shell.ActualHeight);

        var snapshot = new MorphSnapshot(
            Left, Top, presentedWidth, presentedHeight,
            Math.Clamp(Shell.Opacity, 0, 1),
            Math.Clamp(_shellBorderBrush?.Opacity ?? 1, 0, 1),
            ShellCornerRadius, ShellTopCornerRadius,
            ShellContent.Opacity, ContentTranslate.Y,
            _morphOpenWidth, _morphOpenHeight, _morphClosedHeight,
            (ShellContent.Effect as BlurEffect)?.Radius ?? 0,
            shadow?.BlurRadius ?? NotchShadowBlurRadius,
            shadow?.ShadowDepth ?? NotchShadowDepth,
            shadow?.Opacity ?? 0,
            // Read before the clocks go: the springs only know their speed while they still run.
            new MorphMomentum(
                Motion.VelocityOf(this, LeftProperty), Motion.VelocityOf(this, TopProperty),
                Motion.VelocityOf(Shell, WidthProperty), Motion.VelocityOf(Shell, HeightProperty),
                Motion.VelocityOf(this, ShellCornerRadiusProperty), Motion.VelocityOf(this, ShellTopCornerRadiusProperty)));
        ClearMorphAnimations();
        // Clearing a fade reveals its base value. Retire the opening snapshot
        ResetNotchMorphSnapshot();
        Left = snapshot.Left;
        Top = snapshot.Top;
        ShellScale.ScaleX = 1;
        ShellScale.ScaleY = 1;
        Shell.Opacity = snapshot.ShellOpacity;
        Shell.Width = snapshot.Width;
        Shell.Height = snapshot.Height;
        ShellCornerRadius = snapshot.CornerRadius;
        ShellTopCornerRadius = snapshot.TopCornerRadius;
        if (_shellBorderBrush != null) _shellBorderBrush.Opacity = snapshot.BorderOpacity;
        ShellContent.Opacity = snapshot.ContentOpacity;
        ContentTranslate.Y = snapshot.ContentTranslateY;
        ShellContent.Effect = null;
        SetMorphShadow();
        return snapshot;
    }

    private void ClearMorphAnimations()
    {
        Shell.BeginAnimation(OpacityProperty, null);
        ShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ShellShake.BeginAnimation(TranslateTransform.XProperty, null);
        Shell.BeginAnimation(WidthProperty, null);
        Shell.BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
        BeginAnimation(ShellCornerRadiusProperty, null);
        BeginAnimation(ShellTopCornerRadiusProperty, null);
        Motion.Forget(Shell, WidthProperty);
        Motion.Forget(Shell, HeightProperty);
        Motion.Forget(this, LeftProperty);
        Motion.Forget(this, TopProperty);
        Motion.Forget(this, ShellCornerRadiusProperty);
        Motion.Forget(this, ShellTopCornerRadiusProperty);
        _shellBorderBrush?.BeginAnimation(Brush.OpacityProperty, null);
        ShellContent.BeginAnimation(OpacityProperty, null);
        ContentTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        NotchMorphSnapshot.Visibility = Visibility.Hidden;
        NotchMorphSnapshot.BeginAnimation(OpacityProperty, null);
        NotchMorphSnapshot.BeginAnimation(WidthProperty, null);
        NotchMorphSnapshot.BeginAnimation(HeightProperty, null);
        NotchMorphSnapshot.Opacity = 0;
        if (Shell.Effect is DropShadowEffect shellShadow)
        {
            shellShadow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, null);
            shellShadow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, null);
            shellShadow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
        }
        if (ShellContent.Effect is System.Windows.Media.Effects.BlurEffect blur)
            blur.BeginAnimation(System.Windows.Media.Effects.BlurEffect.RadiusProperty, null);
    }

    private bool TryGetNotchRect(
        out (double Left, double Top, double Width, double Height, double TopCornerRadius, double BottomCornerRadius) rect)
    {
        if (GetMorphHost() is { } morphHost)
        {
            rect = morphHost.GetSpotlightMorphRect();
            return rect.Width > 0 && rect.Height > 0;
        }

        rect = default;
        return false;
    }

    private void SetNotchMorphActive(bool active)
    {
        GetMorphHost()?.SetSpotlightMorphActive(active);
    }

    private void SetMorphSessionActive(bool active)
    {
        GetMorphHost()?.SetSpotlightMorphSessionActive(active);
    }

    private void ReleaseMorphSession()
    {
        SetNotchMorphActive(false);
        SetMorphSessionActive(false);
    }

    private ISpotlightMorphHost? GetMorphHost() =>
        MorphHostOverride ?? Owner as ISpotlightMorphHost;

    private SolidColorBrush EnsureShellBorderBrush()
    {
        if (_shellBorderBrush != null) return _shellBorderBrush;
        _shellBorderBrush = new SolidColorBrush(System.Windows.Media.Colors.Transparent);
        Shell.BorderBrush = _shellBorderBrush;
        return _shellBorderBrush;
    }

    private void AnimateShellBorder(double from, double to, TimeSpan duration)
    {
        SolidColorBrush brush = EnsureShellBorderBrush();
        brush.BeginAnimation(Brush.OpacityProperty, null);
        brush.Opacity = from;
        var fade = CreateAnimation(from, to, duration,
            new QuadraticEase { EasingMode = EasingMode.EaseOut });
        brush.BeginAnimation(Brush.OpacityProperty, fade);
    }

    private void AnimateMorphEars(double fromOpacity, double toOpacity, TimeSpan duration, TimeSpan beginTime)
    {
        if (ShellLeftEar == null || ShellRightEar == null) return;
        if (IsLiquidGlassEnabled)
        {
            ShellLeftEar.Opacity = 0;
            ShellRightEar.Opacity = 0;
            ShellLeftEar.Visibility = Visibility.Collapsed;
            ShellRightEar.Visibility = Visibility.Collapsed;
            return;
        }

        ShellLeftEar.BeginAnimation(OpacityProperty, null);
        ShellRightEar.BeginAnimation(OpacityProperty, null);
        ShellLeftEar.Opacity = fromOpacity;
        ShellRightEar.Opacity = fromOpacity;

        if (Math.Abs(fromOpacity - toOpacity) < 0.001 || duration <= TimeSpan.Zero) return;

        var anim = new DoubleAnimation(fromOpacity, toOpacity, duration)
        {
            BeginTime = beginTime,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(anim, Math.Min(60, AnimationConfig.TargetFps));

        ShellLeftEar.BeginAnimation(OpacityProperty, anim);
        ShellRightEar.BeginAnimation(OpacityProperty, anim);
    }

    private void RestoreShadow()
    {
        Shell.Effect = null;
    }

    private void SetMorphShadow() => RestoreShadow();

    private void AnimateMorphShadow() => RestoreShadow();

    private DoubleAnimation CreateAnimation(
        double from,
        double to,
        TimeSpan duration,
        IEasingFunction easing,
        bool synchronizedMorph = false)
    {
        var animation = new DoubleAnimation(from, to, duration) { EasingFunction = easing };
        Timeline.SetDesiredFrameRate(animation,
            AnimationConfig.TargetFps);
        return animation;
    }

    private static IEasingFunction CreateMorphEase() =>
        new CubicBezierEase(0.16, 1.0, 0.3, 1.0) { EasingMode = EasingMode.EaseIn };

    public static readonly DependencyProperty ShellCornerRadiusProperty =
        DependencyProperty.Register(
            nameof(ShellCornerRadius),
            typeof(double),
            typeof(SpotlightWindow),
            new PropertyMetadata(ExpandedCornerRadius, OnShellCornerRadiusChanged));

    // The classic notch has square top corners while the dynamic island is a
    public static readonly DependencyProperty ShellTopCornerRadiusProperty =
        DependencyProperty.Register(
            nameof(ShellTopCornerRadius),
            typeof(double),
            typeof(SpotlightWindow),
            new PropertyMetadata(ExpandedCornerRadius, OnShellCornerRadiusChanged));

    public double ShellCornerRadius
    {
        get => (double)GetValue(ShellCornerRadiusProperty);
        set => SetValue(ShellCornerRadiusProperty, value);
    }

    public double ShellTopCornerRadius
    {
        get => (double)GetValue(ShellTopCornerRadiusProperty);
        set => SetValue(ShellTopCornerRadiusProperty, value);
    }

    private static void OnShellCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SpotlightWindow window)
        {
            double top = Math.Max(0, window.ShellTopCornerRadius);
            double bottom = Math.Max(0, window.ShellCornerRadius);
            var corners = new CornerRadius(top, top, bottom, bottom);
            window.Shell.CornerRadius = corners;
            window.NotchMorphSnapshot.CornerRadius = corners;
            window.SyncGlassCornerRadius(corners);
        }
    }

    private readonly record struct MorphSnapshot(
        double Left,
        double Top,
        double Width,
        double Height,
        double ShellOpacity,
        double BorderOpacity,
        double CornerRadius,
        double TopCornerRadius,
        double ContentOpacity,
        double ContentTranslateY,
        double MorphOpenWidth,
        double MorphOpenHeight,
        double MorphClosedHeight,
        double ContentBlurRadius,
        double ShadowBlurRadius,
        double ShadowDepth,
        double ShadowOpacity,
        MorphMomentum Momentum)
    {
        public MorphGeometry Geometry => new(Left, Top, Width, Height, CornerRadius, TopCornerRadius);
    }

    /// <summary>The part of the shell that travels between the notch and Spotlight.</summary>
    private readonly record struct MorphGeometry(
        double Left, double Top, double Width, double Height, double CornerRadius, double TopCornerRadius);

    /// <summary>How fast each part of <see cref="MorphGeometry"/> was moving, in units per second.</summary>
    private readonly record struct MorphMomentum(
        double Left, double Top, double Width, double Height, double CornerRadius, double TopCornerRadius);

    /// <summary>
    /// Sends the shell's geometry from <paramref name="from"/> to <paramref name="to"/> on one shared spring, each
    /// part starting with its speed from <paramref name="speed"/>. <paramref name="landed"/> runs once every part
    /// has come to rest, always on a later dispatcher turn, so a morph with nowhere to go never lands inside the
    /// code that started it.
    /// </summary>
    private void SpringMorphGeometry(SpringMotion spring, MorphGeometry from, MorphMomentum speed, MorphGeometry to,
        Action landed)
    {
        int moving = 6;
        void PartLanded()
        {
            if (--moving == 0) Dispatcher.BeginInvoke(landed, DispatcherPriority.Normal);
        }

        Motion.To(this, LeftProperty, to.Left, spring, from: from.Left, velocity: speed.Left, done: PartLanded);
        Motion.To(this, TopProperty, to.Top, spring, from: from.Top, velocity: speed.Top, done: PartLanded);
        Motion.To(Shell, WidthProperty, to.Width, spring, from: from.Width, velocity: speed.Width, done: PartLanded);
        _openingMorphHeightTarget = _isClosing ? 0 : to.Height;
        Motion.To(Shell, HeightProperty, to.Height, spring, from: from.Height, velocity: speed.Height, done: PartLanded, keep: true);
        Motion.To(this, ShellCornerRadiusProperty, to.CornerRadius, spring,
            from: from.CornerRadius, velocity: speed.CornerRadius, done: PartLanded);
        Motion.To(this, ShellTopCornerRadiusProperty, to.TopCornerRadius, spring,
            from: from.TopCornerRadius, velocity: speed.TopCornerRadius, done: PartLanded);
    }
}
