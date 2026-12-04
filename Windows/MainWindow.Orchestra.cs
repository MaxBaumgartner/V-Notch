using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VNotch.Controls;
using VNotch.Controllers;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.ClaudeCode;
using VNotch.Services.Orchestra;

namespace VNotch;

public partial class MainWindow
{
    private const double OrchestraViewWidth = 580;
    private const double OrchestraViewHeight = 400;
    private static readonly ImageSource OrchestraPillIcon = CreateOrchestraPillIcon();
    private OrchestraData? _orchestraData;
    private OrchestraGraphView? _orchestraView;
    private OrchestraGraphWindow? _orchestraWindow;
    private DispatcherTimer? _orchestraClock;
    private bool _orchestraPill;
    private string? _orchestraPillRunId;

    private List<ClaudeSession> _orchestraClaudeSessions = [];
    private List<ClaudeSession> _claudeLiveSessions = [];
    private ClaudeSession? _claudeLiveSession => _claudeLiveSessions.FirstOrDefault();
    private DispatcherTimer? _orchestraLiveClock;

    private void UpdateOrchestraClaudeSessions()
    {
        if (_claudeTracker == null) return;
        bool wasLive = _claudeLiveSession != null;
        _orchestraClaudeSessions = ControlCenterView.FocusOrder(_claudeTracker.GetSessions(), pinned: null);
        // Switched off (the eye in the Claude tab): the sessions stay in Orchestra and nothing of them shows in the closed notch.
        _claudeLiveSessions = _settings?.ShowClaudeInNotch == false ? [] : _orchestraClaudeSessions
            .Where(s => s.Status is ClaudeSessionStatus.Working or ClaudeSessionStatus.Waiting).ToList();
        if (!wasLive && _claudeLiveSession != null && _orchestraData != null) WakeFromIdle();
        _orchestraView?.UpdateClaudeSessions(_orchestraClaudeSessions);
        _orchestraWindow?.UpdateClaudeSessions(_orchestraClaudeSessions);
        ArrangeLiveActivities(_currentMediaInfo, applyCompact: true);
        SyncOrchestraLiveClock();
        RefreshOrchestraPill();
        RefreshCodexJobPill();
        _idleAutoHide?.Recheck();
    }

    private void OrchestraLive_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncOrchestraLiveClock();

    private void SyncOrchestraLiveClock()
    {
        bool allowed = !_cleanedUp && _isNotchVisible && !_isHiddenByFullscreen;
        var lead = allowed && OrchestraLive?.IsVisible == true ? _claudeLiveSession : null;
        var orb = allowed && _bubbleShown && _bubbleActivity == LiveActivity.Claude && ActivityBubble?.IsVisible == true
            ? _bubbleClaudeSessions.FirstOrDefault() : null;
        var motion = !_bubbleListMode && !AnimationConfig.ReduceMotion ? orb?.Status : null;
        if (motion != _orbStarMotion)
        {
            _orbStarMotion = motion;
            AnimateOrbStar(motion);
        }
        if (lead != null)
        {
            OrchestraLiveIcon.Fill = OrchestraLiveStatus.Foreground = OrchestraGraphView.ClaudeStatusBrush(lead.Status);
            OrchestraLiveStatus.Text = Loc.Get(ClaudeStatusKey(lead));
        }
        if (lead == null && (orb == null || !_bubbleOpen))
        {
            _orchestraLiveClock?.Stop();
            return;
        }

        UpdateOrchestraLiveElapsed();
        if (_orchestraLiveClock == null)
        {
            _orchestraLiveClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _orchestraLiveClock.Tick += (_, _) => UpdateOrchestraLiveElapsed();
        }
        _orchestraLiveClock.Start();
    }

    private void UpdateOrchestraLiveElapsed()
    {
        if (OrchestraLive.IsVisible && _claudeLiveSession is { } current)
            OrchestraLiveElapsed.Text = ControlCenterView.FormatElapsed(DateTime.UtcNow - (current.TurnStartedUtc ?? DateTime.UtcNow));
        if (_bubbleOpen && _bubbleActivity == LiveActivity.Claude) UpdateBubbleContent();
    }

    private bool IsOrchestraView => _transitionCoordinator?.CurrentView == NotchView.Orchestra;
    private bool IsOrchestraPillShown => _isClaudeNotificationVisible && _orchestraPill;
    private bool HasRunningOrchestraJob => _settings?.ShowCodexJobsInNotch == true && _orchestraData?.Snapshot.Active.Count > 0;
    private bool IsOrchestraMenuOpen => _orchestraView?.IsMenuOpen == true;

    private void ApplyOrchestraSetting(bool enabled)
    {
        if (_cleanedUp || enabled == (_orchestraData != null)) return;
        if (!enabled)
        {
            if (IsOrchestraPillShown || _isOrchestraPeek || IsClaudeDonePillShown) AnimateClaudeNotificationOut();
            _claudeDone.Clear();
            DisposeOrchestra();
            UpdateOrchestraClaudeSessions();
            SyncCodexJobs();
            return;
        }

        var data = new OrchestraData();
        _orchestraData = data;
        var view = new OrchestraGraphView(compact: true, data)
        {
            ReadClaudeLimit = () => _claudeUsage?.Latest?.FiveHour
        };
        _orchestraView = view;
        view.OpenLargeRequested += OpenOrchestraFromPanel;
        OrchestraContent.Children.Add(view);
        _orchestraClock ??= CreateOrchestraClock();
        data.Changed += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => PresentOrchestra(data));
        if (IsCodexJobPillShown) AnimateClaudeNotificationOut();
        SyncCodexJobs();
        UpdateOrchestraClaudeSessions();
        PresentOrchestra(data);
    }

    private void DisposeOrchestra()
    {
        _orchestraClock?.Stop();
        _orchestraWindow?.Close();
        _orchestraWindow = null;
        if (_orchestraView != null)
        {
            _orchestraView.OpenLargeRequested -= OpenOrchestraFromPanel;
            OrchestraContent.Children.Remove(_orchestraView);
            _orchestraView = null;
        }
        _orchestraData?.Dispose();
        _orchestraData = null;
    }

    private DispatcherTimer CreateOrchestraClock()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => RefreshOrchestraPill();
        return timer;
    }

    private void PresentOrchestra(OrchestraData data)
    {
        if (_cleanedUp || !ReferenceEquals(data, _orchestraData)) return;
        var snapshot = data.Snapshot;
        _orchestraView?.Update(snapshot);
        _orchestraWindow?.Update(snapshot);
        if (HasRunningOrchestraJob)
        {
            if (_orchestraClock?.IsEnabled == false) WakeFromIdle();
            _orchestraClock?.Start();
        }
        else
        {
            _orchestraClock?.Stop();
            _idleAutoHide?.Recheck();
        }
        RefreshOrchestraPill();
    }

    private void RefreshOrchestraPill()
    {
        if (_cleanedUp || _orchestraData == null) return;
        var snapshot = _orchestraData.Snapshot;
        var lead = snapshot.Active.FirstOrDefault(run => !run.IsReview) ?? snapshot.Active.FirstOrDefault();
        if (_settings?.ShowCodexJobsInNotch != true || lead == null || _claudeLiveSession != null ||
            !CanShowClaudeAttention || _isExpanded || _isMusicExpanded || _isAnimating ||
            _isGreetingActive || _isClaudeWaiting)
        {
            if (IsOrchestraPillShown) AnimateClaudeNotificationOut();
            return;
        }
        if (!IsOrchestraPillShown && (_isClaudeNotificationVisible ||
            _compactPillArbiter.ActiveSlot != CompactPillSlot.None ||
            _claudeDone.Exists(note => note.Until > DateTime.UtcNow))) return;

        var status = FormatOrchestraPillStatus(snapshot, lead, DateTimeOffset.UtcNow);
        string title = string.IsNullOrWhiteSpace(lead.Title) ? "Orchestra" : lead.Title;
        if (!IsOrchestraPillShown || _orchestraPillRunId != lead.Id || ClaudeNotificationTitle.Text != title)
        {
            if (!ShowCompactNotification(title, status, OrchestraPillIcon, isClaude: false, tap: null,
                    doneSessionId: null, glyph: null, duration: null, accent: null, orchestraPill: true)) return;
            _orchestraPillRunId = lead.Id;
            Typography.SetNumeralAlignment(ClaudeNotificationStatus, FontNumeralAlignment.Tabular);
        }
        else if (ClaudeNotificationStatus.Text != status)
        {
            var oldLength = ClaudeNotificationStatus.Text.Length;
            ClaudeNotificationStatus.Text = status;
            if (oldLength != status.Length) FitNotchToPill();
        }
    }

    private static string FormatOrchestraPillStatus(OrchestraSnapshot snapshot, OrchestraRun run, DateTimeOffset now)
    {
        var budget = snapshot.Budget.Claude;
        var usage = new List<string>(2);
        if (budget?.FiveHour is { } fiveHour) usage.Add($"5h {fiveHour.Used:0}%");
        if (budget?.Week is { } week) usage.Add($"W {week.Used:0}%");
        string allowance = usage.Count == 0 ? "" : $"  ·  Claude {string.Join(" / ", usage)}";
        string count = snapshot.Active.Count > 1 ? $"  +{snapshot.Active.Count - 1}" : "";
        var elapsed = now > run.StartedAt ? now - run.StartedAt : TimeSpan.Zero;
        return CodexJob.FormatElapsed(elapsed) + count + allowance;
    }

    private void ClearOrchestraPill()
    {
        if (!_orchestraPill) return;
        _orchestraPill = false;
        _orchestraPillRunId = null;
        Typography.SetNumeralAlignment(ClaudeNotificationStatus, FontNumeralAlignment.Normal);
    }

    private void OrchestraIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_orchestraData != null && !IsOrchestraView) NavigateToNotchView(NotchView.Orchestra);
    }

    private void OpenOrchestraPillMenu(object sender, MouseButtonEventArgs e)
    {
        if (!IsOrchestraPillShown || IsSpeakerDragSwitch) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = ClaudeNotification, Placement = PlacementMode.MousePoint };
        var open = new MenuItem { Header = "Open full graph" };
        open.Click += (_, _) => OpenOrchestraWindow(fromPanel: false);
        menu.Items.Add(open);
        menu.IsOpen = true;
    }

    private void OpenOrchestraFromPanel() => OpenOrchestraWindow(fromPanel: true);

    private void OpenOrchestraWindow(bool fromPanel)
    {
        if (_orchestraData == null) return;
        if (_orchestraWindow == null)
        {
            var window = new OrchestraGraphWindow(_orchestraData)
            {
                ReadClaudeLimit = () => _claudeUsage?.Latest?.FiveHour
            };
            window.Closed += (_, _) => _orchestraWindow = null;
            _orchestraWindow = window;
        }
        _orchestraWindow.Update(_orchestraData.Snapshot);
        _orchestraWindow.UpdateClaudeSessions(_orchestraClaudeSessions);
        if (fromPanel && _orchestraView != null) _orchestraWindow.ShowSelectionFrom(_orchestraView);
        if (!_orchestraWindow.IsVisible) _orchestraWindow.Show();
        if (_orchestraWindow.WindowState == WindowState.Minimized) _orchestraWindow.WindowState = WindowState.Normal;
        _orchestraWindow.Activate();
    }

    private static readonly TimeSpan ClaudePeekDelay = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan ClaudePeekLinger = TimeSpan.FromMilliseconds(500);
    private DispatcherTimer? _orchestraPeekTimer;
    private bool _isOrchestraPeek;

    /// <summary>
    /// The pointer rests on the closed notch while Claude works: after a moment the session's name and what it
    /// is doing unfold. With music the cover keeps its own hover, so only the right half peeks.
    /// </summary>
    private void OnNotchHoverForOrchestraPeek(bool entered)
    {
        if (!entered)
        {
            _orchestraPeekTimer?.Stop();
            if (_isOrchestraPeek && _isClaudeNotificationVisible && _claudeNotificationTimer != null)
            {
                _claudeNotificationTimer.Stop();
                _claudeNotificationTimer.Interval = ClaudePeekLinger;
                _claudeNotificationTimer.Start();
            }
            return;
        }
        if (_orchestraData == null || _claudeLiveSession == null || _isExpanded || (_isClaudeNotificationVisible && !IsJobPillShown)) return;
        if (_orchestraPeekTimer == null)
        {
            _orchestraPeekTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = ClaudePeekDelay };
            _orchestraPeekTimer.Tick += (_, _) => TryShowOrchestraPeek();
        }
        _orchestraPeekTimer.Stop();
        _orchestraPeekTimer.Start();
    }

    private void TryShowOrchestraPeek()
    {
        // Keeps looking while the pointer stays, e.g. until it moves off the cover.
        if (!NotchBorder.IsMouseOver || _orchestraData == null || _claudeLiveSession is not { } session || _isExpanded || _isAnimating)
        {
            _orchestraPeekTimer?.Stop();
            return;
        }
        if ((_isClaudeNotificationVisible && !IsJobPillShown) || _isCompactThumbnailHovered) return;
        // In the orb beside the music, Claude opens there on a tap instead.
        if (_mainActivity != LiveActivity.Claude) return;

        _orchestraPeekTimer?.Stop();
        if (!ShowNotchPill(session.Name, ClaudePeekStatus(session), appIcon: OrchestraPillIcon, isClaude: false, tap: null, accent: OrchestraGraphView.ClaudeStatusBrush(session.Status))) return;
        // Stays while hovered; leaving starts a short linger instead.
        _isOrchestraPeek = true;
        _claudeNotificationTimer?.Stop();
    }

    private static string ClaudePeekStatus(ClaudeSession session)
    {
        if (session.Status == ClaudeSessionStatus.Waiting) return Loc.Get("control.claude.waiting");
        string doing = session.Activity is { Length: > 0 } activity ? activity : Loc.Get("control.claude.thinking");
        return session.TurnStartedUtc is { } started
            ? $"{doing}  ·  {ControlCenterView.FormatElapsed(DateTime.UtcNow - started)}"
            : doing;
    }

    private static ImageSource CreateOrchestraPillIcon()
    {
        var image = new DrawingImage(new GeometryDrawing(CodexJobMist, null, OrchestraGlyph.Data));
        image.Freeze();
        return image;
    }
}
