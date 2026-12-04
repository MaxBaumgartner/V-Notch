using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VNotch.Services;
using VNotch.Services.Orchestra;

namespace VNotch.Controls;

internal sealed partial class OrchestraGraphView : UserControl
{
    private static readonly Brush Ink = UiPalette.PrimaryBrush;
    private static readonly Brush Muted = UiPalette.SecondaryBrush;
    private static readonly Brush Hairline = Paint(0x20FFFFFF);
    private static readonly Brush Tile = Paint(0x14FFFFFF);
    private static readonly Brush Selected = Paint(0x28FFFFFF);
    private static readonly Brush Hover = Paint(0x32FFFFFF);
    private static readonly Brush ClaudeTint = Paint(0xFFE6C88F);
    private static readonly Brush CodexTint = Paint(0xFF8FA9C4);
    private static readonly Brush ChatTint = UiPalette.NotificationIndigoBrush;
    private static readonly Brush Sage = Paint(0xFF9DBDB1);
    private static readonly Brush Rose = Paint(0xFFC99790);

    private readonly bool _compact;
    private readonly OrchestraData _data;
    private readonly Grid _root = new();
    private readonly DispatcherTimer _clock;
    private readonly List<(TextBlock Text, Func<string> Read)> _clocks = [];
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private readonly List<ScrollViewer> _scrolls = [];
    private OrchestraSnapshot _snapshot;
    private bool _dirty = true;
    private bool _activeOnly = true;
    private TimeSpan _period = TimeSpan.FromDays(1);
    private Metric _metric;
    private Node? _selection;
    private string? _runId;
    private bool _showTools;
    private int _runLimit = 40;
    private int _historyLimit = 50;
    private CancellationTokenSource? _historyLoad;
    private bool _historyPending;
    private StackPanel? _timelineSteps;
    private OrchestraRun? _timelineRun;
    private IReadOnlyList<OrchestraHistoryEntry> _shownSteps = [];
    private string? _historyAnchor;
    private string? _lastRunClick;
    private int _lastRunClickAt;

    public event Action? OpenLargeRequested;
    internal bool IsMenuOpen { get; private set; }

    public OrchestraGraphView(bool compact, OrchestraData data)
    {
        _compact = compact;
        _data = data;
        _snapshot = data.Snapshot;
        FontFamily = AppFonts.Get();
        Foreground = Ink;
        _root.Margin = compact ? new Thickness(18, 8, 18, 12) : new Thickness(26, 20, 26, 22);
        Content = _root;
        _clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clock.Tick += (_, _) =>
        {
            foreach (var (label, read) in _clocks) label.Text = read();
            RefreshClaudeTokens();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _dirty) Render();
            else if (!IsVisible)
            {
                _dirty = true;
                _historyLoad?.Cancel();
            }
            SyncClock();
        };
    }

    public void Update(OrchestraSnapshot snapshot)
    {
        bool changed = !SamePresentation(_snapshot, snapshot);
        _snapshot = snapshot;
        _dirty |= changed;
        if (!IsVisible || IsMenuOpen) return;
        if (_dirty) Render(preserveScroll: true);
        else if (_timelineRun is { IsActive: true } run && _timelineSteps is { } steps)
        {
            if (_historyLoad == null) _ = LoadTimeline(run, steps);
            else _historyPending = true;
        }
    }

    private static bool SamePresentation(OrchestraSnapshot left, OrchestraSnapshot right) =>
        SameRuns(left.Active, right.Active) && SameRuns(left.Runs, right.Runs) && SameRuns(left.QueueAttempts, right.QueueAttempts) &&
        left.Queue.SequenceEqual(right.Queue) && left.Slots.SequenceEqual(right.Slots) && left.CosInstances.SequenceEqual(right.CosInstances) &&
        left.Reports.SequenceEqual(right.Reports) && left.Budget with { Codex = right.Budget.Codex } == right.Budget &&
        left.Budget.Codex.SequenceEqual(right.Budget.Codex);

    private static bool SameRuns(IReadOnlyList<OrchestraRun> left, IReadOnlyList<OrchestraRun> right) =>
        left.Count == right.Count && left.Zip(right).All(pair =>
            ReferenceEquals(pair.First.Findings, pair.Second.Findings) ? pair.First == pair.Second :
                (pair.First with { Findings = pair.Second.Findings }) == pair.Second && pair.First.Findings.SequenceEqual(pair.Second.Findings));

    public void ShowSelectionFrom(OrchestraGraphView source)
    {
        _selection = source._selection;
        _runId = source._runId;
        _historyAnchor = source._historyAnchor;
        if (_runId != null && _snapshot.Runs.Any(run => run.Id == _runId && !InPeriod(run))) _period = source._period;
        _runLimit = 40;
        _historyLimit = 50;
        _showTools = _selection is { IsWorker: true } && _runId != null;
        _dirty = true;
        if (IsVisible) Render();
    }

    private void Select(Node? node, string? runId = null, string? historyAnchor = null, bool preserveScroll = false)
    {
        bool changedNode = _selection != node;
        if (changedNode) _runLimit = 40;
        if (changedNode || _runId != runId) _historyLimit = 50;
        _selection = node;
        _runId = runId;
        _historyAnchor = historyAnchor;
        Render(preserveScroll);
        if (!changedNode || !IsVisible || AnimationConfig.ReduceMotion || !AnimationConfig.ClientAreaAnimation) return;
        var body = _compact ? _root.Children[1] : ((Grid)_root.Children[2]).Children[1];
        var translate = new TranslateTransform();
        body.RenderTransform = translate;
        Motion.To(body, OpacityProperty, 1, Motion.StatusRollIn, from: .78);
        Motion.To(translate, TranslateTransform.YProperty, 0, Motion.StatusRollIn, from: 4);
    }

    private void Render(bool preserveScroll = false)
    {
        _dirty = false;
        _historyLoad?.Cancel();
        _historyPending = false;
        _timelineSteps = null;
        _timelineRun = null;
        _shownSteps = [];
        _clocks.Clear();
        _claudeTokenRow = null;
        var offsets = preserveScroll ? _scrolls.Select(s => s.VerticalOffset).ToArray() : [];
        _scrolls.Clear();
        _root.Children.Clear();
        _root.RowDefinitions.Clear();
        AddRow(_root, _compact ? CompactHeader() : WindowHeader(), GridLength.Auto);

        if (_compact)
        {
            AddRow(_root, _selection == null ? Graph() : Details(_selection.Value), Star());
        }
        else
        {
            AddRow(_root, MetricChips(), GridLength.Auto);
            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(1.55), MinWidth = 350 });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(), MinWidth = 322 });
            var graphHost = Box(Scroll(Graph()), new Thickness(16), Tile, Hairline, 16);
            graphHost.Margin = new Thickness(0, 0, 14, 0);
            split.Children.Add(graphHost);
            var side = _selection is { } node ? Details(node) : Overview();
            Grid.SetColumn(side, 1);
            split.Children.Add(side);
            AddRow(_root, split, Star());
        }

        for (int i = 0; i < Math.Min(offsets.Length, _scrolls.Count); i++)
            _scrolls[i].ScrollToVerticalOffset(offsets[i]);
        SyncClock();
        RefreshClaudeTokens();
    }

    private void SyncClock()
    {
        if (IsVisible && (_clocks.Count != 0 ||
            _claudeTokenRow != null && _claudeSessions.FirstOrDefault()?.TranscriptPath is { Length: > 0 })) _clock.Start();
        else _clock.Stop();
    }

    private TextBlock Clock(Func<string> read, double size = 11, Brush? ink = null)
    {
        var text = Number(read(), size, ink ?? Muted);
        _clocks.Add((text, read));
        return text;
    }

    private static readonly ControlTemplate ButtonTemplate = MakeButtonTemplate();

    private static ControlTemplate MakeButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Surface");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, new TemplateBindingExtension(HorizontalContentAlignmentProperty));
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        template.Triggers.Add(new Trigger
        {
            Property = IsMouseOverProperty, Value = true,
            Setters = { new Setter(Border.BackgroundProperty, Hover, "Surface") }
        });
        template.Triggers.Add(new Trigger
        {
            Property = IsKeyboardFocusedProperty, Value = true,
            Setters = { new Setter(Border.BorderBrushProperty, ChatTint, "Surface") }
        });
        template.Triggers.Add(new Trigger
        {
            Property = ButtonBase.IsPressedProperty, Value = true,
            Setters = { new Setter(ButtonFeedback.PressScaleProperty, .98) }
        });
        template.Triggers.Add(new Trigger
        {
            Property = IsEnabledProperty, Value = false,
            Setters = { new Setter(OpacityProperty, .38, "Surface") }
        });
        return template;
    }

    private static Button Button(string label, Action click, object? content = null, bool selected = false,
        bool surface = false, double height = 28, Brush? tint = null)
    {
        var button = new Button
        {
            Template = ButtonTemplate, Content = content ?? Text(label, 12, tint),
            Cursor = Cursors.Hand, MinHeight = height, Padding = new Thickness(8, 4, 8, 4),
            Background = selected ? Selected : surface ? Tile : Brushes.Transparent,
            BorderBrush = surface || selected ? Hairline : Brushes.Transparent,
            BorderThickness = new Thickness(1), HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private static Border Box(UIElement content, Thickness padding, Brush? background = null, Brush? border = null, double radius = 11) =>
        new()
        {
            Child = content, Padding = padding, Background = background ?? Tile,
            BorderBrush = border ?? Hairline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(radius)
        };

    private static TextBlock Text(string text, double size = 12, Brush? color = null, bool bold = false, bool wrap = false) =>
        new()
        {
            Text = text, FontSize = size, Foreground = color ?? Ink,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center
        };

    private static TextBlock Number(string text, double size = 12, Brush? color = null)
    {
        var number = Text(text, size, color, bold: true);
        Typography.SetNumeralAlignment(number, FontNumeralAlignment.Tabular);
        return number;
    }

    private static DockPanel Push(UIElement left, UIElement right)
    {
        var result = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        result.Children.Add(right);
        result.Children.Add(left);
        return result;
    }

    private static GridLength Star(double width = 1) => new(width, GridUnitType.Star);

    private static void AddRow(Grid grid, UIElement element, GridLength size)
    {
        Grid.SetRow(element, grid.RowDefinitions.Count);
        grid.RowDefinitions.Add(new RowDefinition { Height = size });
        grid.Children.Add(element);
    }

    private ScrollViewer Scroll(UIElement content)
    {
        var scroll = new ScrollViewer
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, PanningMode = PanningMode.VerticalOnly
        };
        _scrolls.Add(scroll);
        return scroll;
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static SolidColorBrush Paint(uint value)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value));
        brush.Freeze();
        return brush;
    }

    private static string Time(DateTimeOffset? at) => at?.ToLocalTime().ToString("HH:mm") ?? "";

    private static string Elapsed(TimeSpan value) => value.TotalHours >= 1 ? $"{(int)value.TotalHours} h {value.Minutes:D2} m" :
        value.TotalMinutes >= 1 ? $"{value.Minutes} m {value.Seconds:D2} s" : $"{Math.Max(0, value.Seconds)} s";

    private static string Duration(OrchestraRun run) => Elapsed(run.IsActive ? DateTimeOffset.UtcNow - run.StartedAt : run.Duration);

    private string PeriodLabel => _period.TotalDays == 7 ? "7 days" : _period.TotalHours == 1 ? "1 hour" : "24 hours";

    private IEnumerable<OrchestraRun> PeriodRuns => _snapshot.Runs.Where(InPeriod);
    private IEnumerable<OrchestraRun> QueueAttempts => _snapshot.QueueAttempts.Where(InPeriod);

    private bool InPeriod(OrchestraRun run) => (run.EndedAt ?? run.StartedAt) >= DateTimeOffset.UtcNow - _period;

    private readonly record struct Node(string Kind, string Slot = "")
    {
        public bool IsWorker => Kind is "codex" or "chat";
        public string Name => Kind switch
        {
            "codex" => Slot.Length == 0 ? "Codex · unassigned" : $"Codex {Slot}",
            "chat" => Slot.Length == 0 ? "CoS Chat · unassigned" : $"CoS Chat {Slot}",
            "budget" => "Budget details",
            "queue" => "Queue",
            "supervisor" => "Supervisor",
            "reports" => "CoS reports",
            _ => "Claude"
        };
        public Brush Tint => Kind switch { "codex" => CodexTint, "chat" or "queue" => ChatTint, "supervisor" => Sage, _ => ClaudeTint };
        public static Node Of(OrchestraRun run) => new(run.Provider, (run.Provider == "chat" ? run.ChatAccount : run.Account) ?? "");
    }

    private enum Metric { Runs, Success, Duration, Rounds, Errors }
}
