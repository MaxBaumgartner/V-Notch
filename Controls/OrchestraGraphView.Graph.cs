using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using VNotch.Services;
using VNotch.Services.Orchestra;

namespace VNotch.Controls;

internal sealed partial class OrchestraGraphView
{
    private static readonly Node BudgetNode = new("budget");
    private static readonly Node QueueNode = new("queue");
    private static readonly Node SupervisorNode = new("supervisor");
    private static readonly Node ReportsNode = new("reports");

    private FrameworkElement CompactHeader()
    {
        FrameworkElement title = _selection is { } node
            ? Button($"Back to Orchestra", () => Select(null), Text($"‹  {node.Name}", 15, bold: true))
            : Text("Orchestra", 15, bold: true);
        var budgets = new StackPanel { Orientation = Orientation.Horizontal };
        AddBudget("Claude", _snapshot.Budget.Claude?.FiveHour, ClaudeTint);
        foreach (var account in _snapshot.Budget.Codex.Take(2)) AddBudget(account.Name, account.FiveHour, CodexTint);
        var budget = Button("Budget details", () => Select(BudgetNode), budgets);
        budget.ToolTip = "Five-hour usage · open budget details";
        AttachMenu(budget, new MenuAction("List Codex slots", () => OrchestraActions.ListCodexSlots(_snapshot)));
        var header = Push(title, budget);
        header.Margin = new Thickness(0, 0, 0, 8);
        return header;

        void AddBudget(string name, OrchestraBudgetWindow? window, Brush tint)
        {
            var label = Number($"{name} {Percent(window)}", 11, tint);
            label.Margin = new Thickness(budgets.Children.Count == 0 ? 0 : 11, 0, 0, 0);
            budgets.Children.Add(label);
        }
    }

    private FrameworkElement WindowHeader()
    {
        int count = _snapshot.Active.Count;
        var status = Horizontal(Dot(count > 0 ? Sage : Muted), Text(
            $"{(count > 0 ? $"{count} active {(count == 1 ? "worker" : "workers")}" : "No active workers")}", 12, Muted));
        status.Margin = new Thickness(0, 0, 0, 4);
        var title = Stack(status, Text("Orchestra", 33, bold: true));
        var filters = Horizontal(
            Chip("Active only", _activeOnly, () => { _activeOnly = true; Render(); }),
            Chip("All (24 h)", !_activeOnly, () => { _activeOnly = false; Render(); }),
            Box(Horizontal(
                Chip("1 h", _period.TotalHours == 1, () => ChangePeriod(TimeSpan.FromHours(1))),
                Chip("24 h", _period.TotalHours == 24, () => ChangePeriod(TimeSpan.FromDays(1))),
                Chip("7 days", _period.TotalDays == 7, () => ChangePeriod(TimeSpan.FromDays(7)))),
                new Thickness(3), Brushes.Transparent, Hairline, 9));
        filters.VerticalAlignment = VerticalAlignment.Bottom;
        return Push(title, filters);
    }

    private void ChangePeriod(TimeSpan period)
    {
        _period = period;
        _runLimit = 40;
        Render();
    }

    private FrameworkElement MetricChips()
    {
        var chips = new WrapPanel { Margin = new Thickness(0, 14, 0, 13) };
        foreach (var metric in Enum.GetValues<Metric>())
        {
            var chip = Chip(MetricLabel(metric), _metric == metric, () => { _metric = metric; Render(preserveScroll: true); });
            chip.Margin = new Thickness(0, 0, 6, 0);
            chips.Children.Add(chip);
        }
        return chips;
    }

    private static Button Chip(string label, bool active, Action click) => Button(label, click, selected: active, surface: true, height: 30);

    private FrameworkElement Graph()
    {
        var graph = new Grid();
        AddRow(graph, ClaudeCard(), GridLength.Auto);

        var knownSlots = _snapshot.Slots.Select(s => s.Name).Concat(_snapshot.CosInstances.Select(i => i.Name))
            .Concat(_snapshot.Active.Concat(PeriodRuns).Select(run => Node.Of(run).Slot))
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (knownSlots.Length == 0) knownSlots = ["A", "B"];

        var liveSlots = _snapshot.Active.Select(run => Node.Of(run).Slot).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = _compact || !_activeOnly ? knownSlots : knownSlots.Where(liveSlots.Contains).ToArray();
        if (!_compact && _snapshot.Active.Concat(PeriodRuns).Any(run => Node.Of(run).Slot.Length == 0) && (!_activeOnly || liveSlots.Contains("")))
            columns = [.. columns, ""];

        if (columns.Length > 0)
        {
            var columnGrid = new Grid { MaxWidth = _compact ? double.PositiveInfinity : Math.Min(620, columns.Length * 276) };
            for (int i = 0; i < columns.Length; i++)
            {
                string slot = columns[i];
                var codex = new Node("codex", slot);
                var chat = new Node("chat", slot);
                var column = new Grid { Margin = new Thickness(4, 0, 4, 0) };
                AddRow(column, WorkerCard(codex), GridLength.Auto);
                if (_compact || !_activeOnly || _snapshot.Active.Any(run => Node.Of(run) == chat))
                {
                    AddRow(column, FallbackLink(), GridLength.Auto);
                    AddRow(column, WorkerCard(chat), GridLength.Auto);
                }
                columnGrid.ColumnDefinitions.Add(new ColumnDefinition());
                Grid.SetColumn(column, i);
                columnGrid.Children.Add(column);
            }
            var branch = new Branch(columns.Length, _compact ? 12 : 18) { MaxWidth = columnGrid.MaxWidth };
            AddRow(graph, branch, GridLength.Auto);
            AddRow(graph, columnGrid, GridLength.Auto);
        }

        if (_compact)
        {
            if (_snapshot.Active.Concat(PeriodRuns).Any(run => Node.Of(run).Slot.Length == 0))
            {
                var unknown = Horizontal();
                foreach (string provider in new[] { "codex", "chat" })
                {
                    var node = new Node(provider);
                    if (_snapshot.Active.Concat(PeriodRuns).Any(run => Node.Of(run) == node))
                        unknown.Children.Add(Button(node.Name, () => Select(node), height: 25, tint: node.Tint));
                }
                AddRow(graph, unknown, GridLength.Auto);
            }
            AddRow(graph, new Border(), Star());
            var footer = Push(Horizontal(AuxiliaryButton(SupervisorNode), AuxiliaryButton(QueueNode)),
                Button("Full graph ↗", () => OpenLargeRequested?.Invoke(), tint: ChatTint));
            AddRow(graph, footer, GridLength.Auto);
        }
        else
        {
            if (_activeOnly)
            {
                var idle = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
                foreach (string slot in knownSlots)
                foreach (string provider in new[] { "codex", "chat" })
                {
                    var node = new Node(provider, slot);
                    if (columns.Contains(slot) && (provider == "codex" || _snapshot.Active.Any(run => Node.Of(run) == node))) continue;
                    var chip = Button($"{node.Name} · {State(node, null)}", () => Select(node), surface: true, tint: node.Tint);
                    chip.Margin = new Thickness(3);
                    idle.Children.Add(chip);
                }
                if (idle.Children.Count != 0) AddRow(graph, idle, GridLength.Auto);
            }
            var auxiliary = Stack(AuxiliaryButton(SupervisorNode), AuxiliaryButton(QueueNode));
            auxiliary.Margin = new Thickness(4, 12, 4, 0);
            auxiliary.MaxWidth = 612;
            AddRow(graph, auxiliary, GridLength.Auto);
        }
        return graph;
    }

    private FrameworkElement WorkerCard(Node node)
    {
        var active = _snapshot.Active.Where(run => Node.Of(run) == node).ToArray();
        var finished = PeriodRuns.Where(run => Node.Of(run) == node).ToArray();
        var current = active.FirstOrDefault();
        var lead = current ?? finished.FirstOrDefault();
        var data = new Statistics(finished);
        var state = State(node, current);
        var kind = Text(node.Name.ToUpperInvariant(), 11, node.Tint, bold: true);
        var label = Push(kind, Horizontal(current != null ? Dot(node.Tint) : new Border(), Text(state, 11, Muted)));
        var body = Stack(label);

        if (_compact)
        {
            body.Children.Add(current == null ? Text(lead == null ? "No runs" : $"Last · {lead.Title}", 12, lead == null ? Muted : Ink)
                : Push(Text(current.Title, 12, bold: true), Clock(() => Duration(current))));
            if (node.Kind == "codex") body.Children.Add(OutcomeBar(data));
            body.Children.Add(Text($"{data.Successes} of {data.Runs} succeeded", 11, Muted));
        }
        else
        {
            body.Children.Add(Text(lead?.Title ?? "No runs", 16, bold: true));
            var subtitle = Text(lead?.Model ?? "", 12, Muted);
            body.Children.Add(current == null ? subtitle : Push(subtitle, Clock(() => Duration(current), 12)));
            var featured = Horizontal(Number(MetricValue(data, _metric), 27), Text(MetricLabel(_metric), 12, Muted));
            featured.Margin = new Thickness(0, 5, 0, 2);
            body.Children.Add(featured);
            body.Children.Add(OutcomeBar(data));
            body.Children.Add(Push(Text($"Runs  {data.Runs}", 11, Muted), Text($"Succeeded  {data.Successes}", 11, Sage)));
            body.Children.Add(Push(Text($"Avg.  {MetricValue(data, Metric.Duration)}", 11, Muted), Text($"Rounds  {data.Rounds}", 11, Muted)));
            var note = new Border { Height = 15 };
            if (finished.FirstOrDefault(run => run.Exit != 0) is { } lastFailure)
                note.Child = Text($"{ExitLabel(lastFailure)} · {lastFailure.Title}", 11, Rose);
            body.Children.Add(note);
        }

        body.Margin = new Thickness(0, 0, 0, 1);
        // The card selects the run list. Its separate arrow opens the worker's own tool.
        var button = Button($"Show {node.Name} runs", () => Select(node), body, _selection == node);
        button.Padding = new Thickness(9, 6, 9, 6);
        button.BorderBrush = Brushes.Transparent;
        var grid = new Grid();
        var menu = AttachMenu(button, WorkerActions(node, lead));
        var tools = Horizontal(
            Button($"Open {node.Name}", async () => { if (lead != null) await OrchestraActions.OpenRun(lead, _data, Window.GetWindow(this)); },
                Text("↗", 13, node.Tint), height: 25),
            MenuButton(menu, $"{node.Name} actions"));
        tools.Children[0].IsEnabled = lead != null;
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        tools.VerticalAlignment = VerticalAlignment.Bottom;
        tools.Margin = new Thickness(0, 0, 3, 0);
        // Reserve a toolbar line so hover/press hit areas never cover the card's status or values.
        var toolbar = new Grid { Height = 27 };
        if (active.Length > 1)
        {
            var otherWorkers = Text($"+{active.Length - 1} active", 11, Muted);
            otherWorkers.Margin = new Thickness(9, 0, 0, 0);
            toolbar.Children.Add(otherWorkers);
        }
        toolbar.Children.Add(tools);
        AddRow(grid, button, GridLength.Auto);
        AddRow(grid, toolbar, GridLength.Auto);

        return node.Kind == "chat" ? Dashed(grid, active.Length > 0 || _selection == node ? node.Tint : Hairline)
            : Box(grid, new Thickness(0), Tile, active.Length > 0 || _selection == node ? node.Tint : Hairline);
    }

    private FrameworkElement FallbackLink()
    {
        var link = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        link.Children.Add(DashLine(_compact ? 3 : 7));
        link.Children.Add(Text("Fallback when Codex is full", 10, ChatTint));
        link.Children.Add(DashLine(_compact ? 3 : 7));
        return link;
    }

    private Button AuxiliaryButton(Node node)
    {
        int attempts = QueueAttempts.Count();
        long reviews = PeriodRuns.Sum(r => (long)r.Reviews);
        bool watching = _snapshot.Active.Any(r => r.IsReview || !string.IsNullOrEmpty(r.Supervisor));
        string label = node == SupervisorNode
            ? (_compact ? (watching ? "Supervisor active" : $"Supervisor · {reviews} reviews") : $"Supervisor · {reviews} reviews")
            : (_compact ? $"Queue · {attempts}" : $"Queue · {attempts} unavailable starts · {_snapshot.Queue.Count} queued messages");
        var button = Button(label, () => Select(node), surface: !_compact, height: _compact ? 26 : 34, tint: node.Tint);
        if (!_compact) button.Margin = new Thickness(0, 2, 0, 2);
        if (node == SupervisorNode)
        {
            var reviewed = _snapshot.Active.Concat(_snapshot.Runs).FirstOrDefault(r => r.IsReview);
            AttachMenu(button, new("Open supervisor session", reviewed == null ? null :
                async () => await OrchestraActions.OpenRun(reviewed, _data, Window.GetWindow(this))), new("Toggle supervisor", null));
        }
        else AttachMenu(button, new("Move job to front", null), new("Remove job", null), new("Pause Autoloop", null));
        return button;
    }

    private string State(Node node, OrchestraRun? active)
    {
        if (active != null) return "Working";
        if (node.Kind != "chat") return _snapshot.Slots.Any(s => s.Name == node.Slot) ? "Idle" : "—";
        var instance = _snapshot.CosInstances.FirstOrDefault(i => i.Name == node.Slot);
        var state = instance?.Status ?? (_snapshot.CosInstances.Count == 1 ? _snapshot.Budget.ChatStatus : null);
        return state?.ToLowerInvariant() switch
        {
            "ready" or "online" or "connected" => "Ready",
            "exhausted" or "limited" => "Limited",
            "no-subscription" => "No plan",
            "busy" or "full" => "Busy",
            _ => "Offline"
        };
    }

    private static string Percent(OrchestraBudgetWindow? window) => window == null ? "—" : $"{window.Used:0.#}%";

    private static FrameworkElement OutcomeBar(Statistics stats)
    {
        var band = new Grid { Height = 4, Margin = new Thickness(0, 5, 0, 4), Background = Hairline, ClipToBounds = true };
        if (stats.Runs > 0)
        {
            band.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(stats.Successes) });
            band.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(stats.Errors) });
            band.Children.Add(new Border { Background = Sage });
            var fail = new Border { Background = Rose };
            Grid.SetColumn(fail, 1);
            band.Children.Add(fail);
        }
        return band;
    }

    private sealed class Statistics(IReadOnlyCollection<OrchestraRun> completed)
    {
        public int Runs => completed.Count;
        public int Successes { get; } = completed.Count(run => run.Exit == 0);
        public int Errors => Runs - Successes;
        public long Rounds { get; } = completed.Sum(run => (long)run.Rounds);
        public TimeSpan Average { get; } = completed.Count == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(completed.Average(r => r.Duration.TotalSeconds));
        public string SuccessRate => Runs == 0 ? "—" : $"{(double)Successes / Runs:P0}";
    }

    private static string MetricValue(Statistics stats, Metric metric) => metric switch
    {
        Metric.Success => stats.SuccessRate,
        Metric.Duration => stats.Runs != 0 ? Elapsed(stats.Average) : "—",
        Metric.Rounds => stats.Rounds.ToString(),
        Metric.Errors => stats.Errors.ToString(),
        _ => stats.Runs.ToString()
    };

    private static string MetricLabel(Metric metric) => metric switch
    {
        Metric.Success => "Success rate",
        Metric.Duration => "Avg. duration",
        Metric.Rounds => "Chat rounds",
        Metric.Errors => "Errors",
        _ => "Runs"
    };

    private static string ExitLabel(OrchestraRun run) => run.Exit switch
    {
        null => "Running",
        0 => "Finished",
        124 => "Timed out",
        3221226505 or -1073740791 => "Crashed (0xC0000409)",
        _ => $"Failed (exit {run.Exit})"
    };

    private static StackPanel Horizontal(params UIElement[] children)
    {
        var row = Stack(children);
        row.Orientation = Orientation.Horizontal;
        for (int i = 1; i < row.Children.Count; i++)
            if (row.Children[i] is FrameworkElement element) element.Margin = new Thickness(5, 0, 0, 0);
        return row;
    }

    private static Ellipse Dot(Brush color) => new() { Fill = color, Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };

    private static Rectangle DashLine(double height) => new()
    {
        Width = 1, Height = height, Stroke = ChatTint, StrokeThickness = 1, StrokeDashArray = new DoubleCollection([2, 2])
    };

    private static FrameworkElement Dashed(UIElement content, Brush stroke)
    {
        var grid = new Grid();
        grid.Children.Add(new Rectangle
        {
            Fill = Tile, Stroke = stroke, StrokeThickness = 1, StrokeDashArray = new DoubleCollection([4, 3]),
            RadiusX = 11, RadiusY = 11, IsHitTestVisible = false
        });
        grid.Children.Add(content);
        return grid;
    }

    private sealed class Branch(int columns, double depth) : FrameworkElement
    {
        protected override Size MeasureOverride(Size availableSize) => new(0, depth * 2);

        protected override void OnRender(DrawingContext dc)
        {
            var pen = new Pen(Hairline, 1);
            double mid = ActualWidth / 2;
            double step = ActualWidth / columns;
            dc.DrawLine(pen, new Point(mid, 0), new Point(mid, depth));
            dc.DrawLine(pen, new Point(step / 2, depth), new Point(ActualWidth - step / 2, depth));
            for (int i = 0; i < columns; i++)
            {
                double x = step * (i + .5);
                dc.DrawLine(pen, new Point(x, depth), new Point(x, depth * 2));
            }
        }
    }

    private sealed record MenuAction(string Name, Action? Invoke);

    private ContextMenu AttachMenu(FrameworkElement element, params MenuAction[] actions)
    {
        var menu = new ContextMenu { FontFamily = AppFonts.Get(), Background = Paint(0xFF202025), Foreground = Ink, BorderBrush = Hairline };
        menu.Opened += (_, _) => IsMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            IsMenuOpen = false;
            if (_dirty && IsVisible) Dispatcher.BeginInvoke(() => { if (_dirty && IsVisible) Render(preserveScroll: true); });
        };
        foreach (var action in actions)
        {
            var item = new MenuItem { Header = action.Name, IsEnabled = action.Invoke != null, Foreground = action.Invoke == null ? Muted : Ink };
            if (action.Invoke == null)
            {
                item.ToolTip = "Unavailable for this item";
                ToolTipService.SetShowOnDisabled(item, true);
            }
            item.Click += (_, _) => action.Invoke?.Invoke();
            menu.Items.Add(item);
        }
        element.ContextMenu = menu;
        return menu;
    }

    private static Button MenuButton(ContextMenu menu, string label)
    {
        var button = Button(label, () =>
        {
            menu.PlacementTarget = (FrameworkElement)menu.Tag;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }, Text("⋯", 15, Muted, bold: true), height: 25);
        menu.Tag = button;
        AutomationProperties.SetHelpText(button, "Open context menu");
        return button;
    }
}
