using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.Peripherals;

namespace VNotch;

public partial class MainWindow
{
    private static readonly TimeSpan MouseListenInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MouseAlertRetry = TimeSpan.FromSeconds(30);

    // This fork's mouse and keyboard tab: the Attack Shark X11's settings and Windows' mouse and keyboard settings.
    private bool _isPeripheralsView;
    private X11Mouse? _mouse;
    // The mouse's battery is heard all the time (its receiver sends reports on its own; nothing is sent to it).
    private DispatcherTimer? _mouseListenTimer, _mouseAlertTimer;
    private readonly MouseBatteryAlerts _mouseAlerts = new();
    private MouseBatteryAlert? _pendingMouseAlert;
    private int _pendingMouseBattery;

    private void InitializePeripherals()
    {
        _mouse = new X11Mouse();
        PeripheralsCenter.AttachPeripherals(_mouse, new WindowsPointerSettings());
        PeripheralsCenter.AttachBackdrop(PeripheralsBackdrop);
        PeripheralsCenter.ContentHeightChanged += OnPeripheralsContentHeightChanged;
        PeripheralsCenter.KeyboardInputRequested += OnClaudeKeyboardInputRequested;
        _mouse.BatteryReported += OnMouseBatteryReported;
        _mouseListenTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = MouseListenInterval };
        _mouseListenTimer.Tick += (_, _) => _ = _mouse?.ListenAsync();
        _mouseListenTimer.Start();
        _mouseAlertTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = MouseAlertRetry };
        _mouseAlertTimer.Tick += (_, _) => ShowMouseAlert();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _ = _mouse?.ListenAsync());
    }

    private void DisposePeripherals()
    {
        _mouseListenTimer?.Stop();
        _mouseAlertTimer?.Stop();
        PeripheralsCenter.ContentHeightChanged -= OnPeripheralsContentHeightChanged;
        PeripheralsCenter.KeyboardInputRequested -= OnClaudeKeyboardInputRequested;
        PeripheralsCenter.Dispose();
        if (_mouse != null) _mouse.BatteryReported -= OnMouseBatteryReported;
        _mouse?.Dispose();
        _mouse = null;
    }

    private void PeripheralsIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_isPeripheralsView) NavigateToNotchView(NotchView.Peripherals);
    }

    private void OnMouseBatteryReported(int percent, byte status) => Dispatcher.BeginInvoke(() =>
    {
        if (_cleanedUp) return;
        UpdateMouseBatteryRing(percent, status);
        // Charging makes a waiting low-battery note pointless.
        if (status == MouseBatteryAlerts.Charging && _pendingMouseAlert is MouseBatteryAlert.Low or MouseBatteryAlert.VeryLow) _pendingMouseAlert = null;
        if (_mouseAlerts.Next(percent, status) is not { } alert) return;
        _pendingMouseAlert = alert;
        _pendingMouseBattery = percent;
        ShowMouseAlert();
    });

    /// <summary>The battery note as a pill; when the notch is busy (a fullscreen game or film, a tab open), later.</summary>
    private void ShowMouseAlert()
    {
        if (_cleanedUp || _pendingMouseAlert is not { } alert)
        {
            _mouseAlertTimer?.Stop();
            return;
        }
        bool german = Loc.CurrentLanguage == "de";
        string status = alert switch
        {
            MouseBatteryAlert.Low => german ? $"Akku {_pendingMouseBattery} % – bald laden" : $"Battery {_pendingMouseBattery} % – charge soon",
            MouseBatteryAlert.VeryLow => german ? $"Akku {_pendingMouseBattery} % – jetzt laden" : $"Battery {_pendingMouseBattery} % – charge now",
            _ => german ? "Voll geladen" : "Fully charged"
        };
        bool shown = ShowNotchPill("Attack Shark X11", status, MouseBatteryIcon(alert), isClaude: false,
            tap: () =>
            {
                NavigateToNotchView(NotchView.Peripherals);
                return true;
            }, duration: TimeSpan.FromSeconds(6));
        if (shown)
        {
            RuntimeLog.Log("MOUSE", $"Battery note shown: {alert} at {_pendingMouseBattery} %");
            _pendingMouseAlert = null;
            _mouseAlertTimer?.Stop();
        }
        else _mouseAlertTimer?.Start();
    }

    /// <summary>The ring in the resting notch: shown below 30 % on battery, its arc as full as the battery, red from 15 %.</summary>
    private void UpdateMouseBatteryRing(int percent, byte status)
    {
        if (!MouseBatteryAlerts.ShowsRing(percent, status))
        {
            IdleMouseBattery.Visibility = Visibility.Collapsed;
            return;
        }
        IdleMouseBatteryArc.Data = MouseBatteryArc(percent / 100.0, IdleMouseBattery.Width, IdleMouseBatteryArc.StrokeThickness);
        IdleMouseBatteryArc.Stroke = percent <= MouseBatteryAlerts.LowAt ? LowBatteryBrush : FairBatteryBrush;
        IdleMouseBattery.Visibility = Visibility.Visible;
    }

    private static readonly Brush LowBatteryBrush = Frozen(Color.FromRgb(0xFF, 0x6B, 0x6B));
    private static readonly Brush FairBatteryBrush = Frozen(Color.FromRgb(0xFF, 0xB3, 0x40));


    /// <summary>A clockwise arc from twelve o'clock covering <paramref name="fraction"/> of a circle inside a square of <paramref name="size"/>.</summary>
    internal static Geometry MouseBatteryArc(double fraction, double size, double thickness)
    {
        fraction = Math.Clamp(fraction, 0.02, 0.999);
        double r = (size - thickness) / 2, c = size / 2, angle = fraction * 2 * Math.PI;
        var start = new Point(c, c - r);
        var end = new Point(c + r * Math.Sin(angle), c - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>A battery outline, filled a little and red when low, full and green when charged.</summary>
    private static ImageSource MouseBatteryIcon(MouseBatteryAlert alert)
    {
        bool full = alert == MouseBatteryAlert.Full;
        var fill = new SolidColorBrush(full ? Color.FromRgb(0x3F, 0xB9, 0x6B) : Color.FromRgb(0xFF, 0x6B, 0x6B));
        double level = full ? 1 : alert == MouseBatteryAlert.Low ? .3 : .12;
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(null, new Pen(Brushes.White, 1.8), new RectangleGeometry(new Rect(1.5, 6.5, 18, 11), 2.5, 2.5)));
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(20.5, 9.5, 2, 5), 1, 1)));
        group.Children.Add(new GeometryDrawing(fill, null, new RectangleGeometry(new Rect(3.5, 8.5, 14 * level, 7), 1, 1)));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
