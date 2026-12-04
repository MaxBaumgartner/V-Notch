using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VNotch.Services.Orchestra;

namespace VNotch.Controls;

internal sealed partial class OrchestraGraphView
{
    private FrameworkElement Overview()
    {
        var finished = PeriodRuns.ToArray();
        var stats = new Statistics(finished);
        var summary = new Grid { Margin = new Thickness(0, 8, 0, 14) };
        summary.ColumnDefinitions.Add(new ColumnDefinition());
        summary.ColumnDefinitions.Add(new ColumnDefinition());
        AddTotal(0, 0, stats.Runs.ToString(), "Completed runs");
        AddTotal(0, 1, stats.SuccessRate, "Success rate");
        AddTotal(1, 0, QueueAttempts.Count().ToString(), "Starts waiting for a slot");
        AddTotal(1, 1, finished.Count(r => !string.IsNullOrEmpty(r.FallbackFrom)).ToString(), "Codex → CoS fallbacks");
        var events = Stack(SectionTitle("EVENTS"));
        var entries = _snapshot.Active.Concat(finished).Concat(QueueAttempts.Take(1))
            .OrderByDescending(r => r.EndedAt ?? r.StartedAt)
            .Where(run => !_dismissed.Contains(run.Id)).Take(40).ToArray();
        if (entries.Length == 0) events.Children.Add(Text("No recent events", 12, Muted));
        foreach (var run in entries)
        {
            var node = run.IsQueueAttempt ? QueueNode : Node.Of(run);
            string status = run.IsQueueAttempt ? "No chat slot" : run.IsActive ? "Started"
                : !string.IsNullOrEmpty(run.FallbackFrom) && run.Exit == 0 ? "CoS fallback" : ExitLabel(run);
            var timestamp = Number(Time(run.EndedAt ?? run.StartedAt), 11, Muted);
            timestamp.Width = 39;
            var line = new DockPanel();
            line.Children.Add(timestamp);
            var label = Text($"{status} · {run.Title}", 12, wrap: true);
            var dot = Dot(run.IsQueueAttempt ? ChatTint : run.Exit == 0 ? Sage : run.IsActive ? node.Tint : Rose);
            dot.Margin = new Thickness(0, 0, 7, 0);
            line.Children.Add(dot);
            line.Children.Add(label);
            var button = Button($"Show {run.Title}", () => Select(node, run.Id, run.Exit is 0 or null ? null : "error"), line);
            AttachMenu(button, new MenuAction("Dismiss event", () => { _dismissed.Add(run.Id); Render(preserveScroll: true); }));
            events.Children.Add(button);
        }
        return Box(Scroll(Stack(SectionTitle($"{PeriodLabel.ToUpperInvariant()} TOTAL"), summary, events)), new Thickness(15), Tile);

        void AddTotal(int row, int column, string value, string label)
        {
            if (summary.RowDefinitions.Count <= row) summary.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = Stack(Number(value, 23), Text(label, 12, Muted));
            cell.Margin = new Thickness(0, 4, 4, 6);
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, column);
            summary.Children.Add(cell);
        }
    }

    private FrameworkElement Details(Node node)
    {
        if (!node.IsWorker)
        {
            var content = node.Kind switch
            {
                "claude" => ClaudeDetails(),
                "budget" => BudgetDetails(),
                "queue" => QueueDetails(),
                "supervisor" => SupervisorDetails(),
                _ => ReportDetails()
            };
            if (_compact) return Scroll(content);
            var detail = new Grid();
            AddRow(detail, DetailHeader(node.Name), GridLength.Auto);
            AddRow(detail, Scroll(content), Star());
            return Box(detail, new Thickness(15));
        }

        var runs = _snapshot.Active.Concat(PeriodRuns).Where(run => Node.Of(run) == node).ToArray();
        var previousId = _runId;
        var selected = runs.FirstOrDefault(run => run.Id == _runId) ?? runs.FirstOrDefault();
        if (selected?.Id != previousId) _historyAnchor = null;
        _runId = selected?.Id;
        var runList = Stack(SectionTitle("RUNS"));
        if (runs.Length == 0) runList.Children.Add(Text($"No runs in the last {PeriodLabel}", 12, Muted, wrap: true));
        var clockOffset = _clocks.Count;
        foreach (var run in runs.Take(_runLimit)) runList.Children.Add(RunButton(node, run));
        if (runs.Length > _runLimit)
            runList.Children.Add(Button("Show more runs", () => { _runLimit += 40; Render(preserveScroll: true); }, tint: ChatTint));
        var list = Scroll(runList);
        if (_runId != null && previousId != null && _historyAnchor != null)
        {
            int index = Array.FindIndex(runs, run => run.Id == _runId);
            if (index >= _runLimit)
            {
                _runLimit = index + 1;
                _clocks.RemoveRange(clockOffset, _clocks.Count - clockOffset);
                _scrolls.Remove(list);
                return Details(node);
            }
            runList.Dispatcher.BeginInvoke(() =>
            {
                if (index >= 0 && runList.IsVisible) ((FrameworkElement)runList.Children[index + 1]).BringIntoView();
            });
        }

        var timeline = Timeline(selected);
        var details = new Grid();
        if (_compact)
        {
            details.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(.42) });
            details.ColumnDefinitions.Add(new ColumnDefinition { Width = Star(.58) });
            list.Margin = new Thickness(0, 0, 8, 0);
            var divider = new Border
            {
                BorderBrush = Hairline, BorderThickness = new Thickness(1, 0, 0, 0), Padding = new Thickness(12, 0, 0, 0), Child = timeline
            };
            Grid.SetColumn(divider, 1);
            details.Children.Add(list);
            details.Children.Add(divider);
            return details;
        }
        AddRow(details, DetailHeader(node.Name), GridLength.Auto);
        list.MaxHeight = 208;
        AddRow(details, list, GridLength.Auto);
        AddRow(details, new Border { Background = Hairline, Height = 1, Margin = new Thickness(0, 9, 0, 9) }, GridLength.Auto);
        AddRow(details, timeline, Star());
        return Box(details, new Thickness(15));
    }

    private FrameworkElement DetailHeader(string title)
    {
        var close = Button("Close detail", () => Select(null), Text("×", 16, Muted), surface: true, height: 26);
        var header = Push(Text(title, 18, bold: true), close);
        header.Margin = new Thickness(0, 0, 0, 9);
        return header;
    }

    private Button RunButton(Node node, OrchestraRun run)
    {
        var status = Dot(run.IsActive ? node.Tint : run.Exit == 0 ? Sage : Rose);
        status.Margin = new Thickness(0, 0, 7, 0);
        var row = new DockPanel();
        if (!_compact)
        {
            var stamp = Number(run.IsActive ? "Live" : Time(run.EndedAt), 11, Muted);
            stamp.Width = 37;
            row.Children.Add(stamp);
        }
        row.Children.Add(status);
        var elapsed = run.IsActive ? Clock(() => Duration(run)) : Number(Duration(run), 11, Muted);
        elapsed.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(elapsed, Dock.Right);
        row.Children.Add(elapsed);
        row.Children.Add(Text(run.Title, 12));

        var button = Button(run.Title, () => Select(node, run.Id, preserveScroll: true), row, selected: _runId == run.Id, height: 28);
        button.ToolTip = $"{run.Title}\n{ExitLabel(run)} · {run.Project}";
        // Selection replaces this row, so count clicks by run ID across presentations.
        button.PreviewMouseLeftButtonDown += (_, args) =>
        {
            bool doubleClick = _lastRunClick == run.Id && unchecked((uint)(args.Timestamp - _lastRunClickAt)) <= 500;
            _lastRunClickAt = args.Timestamp;
            _lastRunClick = doubleClick ? null : run.Id;
            if (!doubleClick) return;
            args.Handled = true;
            _ = OrchestraActions.OpenRun(run, _data, Window.GetWindow(this));
        };
        AttachMenu(button, RunActions(run));
        return button;
    }

    private FrameworkElement Timeline(OrchestraRun? run)
    {
        var detail = new Grid();
        AddRow(detail, SectionTitle(run == null ? "HISTORY" : $"HISTORY · {run.Title}"), GridLength.Auto);
        if (run == null)
        {
            AddRow(detail, Text("Select a run to see its history", 12, Muted), GridLength.Auto);
            return detail;
        }

        var meta = Text(ExitLabel(run) + (run.Rounds > 0 ? $" · {run.Rounds} rounds" : "")
            + (run.Queued > 0 ? $" · {run.Queued} queued" : "")
            + (!string.IsNullOrEmpty(run.FallbackFrom) ? $" · Fallback from {run.FallbackFrom}" : ""),
            11, run.Exit is 0 or null ? Muted : Rose, wrap: true);
        meta.Margin = new Thickness(0, 0, 0, 8);
        AddRow(detail, meta, GridLength.Auto);
        var steps = Stack(Text("Reading history…", 12, Muted));
        _timelineSteps = steps;
        _timelineRun = run;
        var scroll = Scroll(steps);
        AddRow(detail, scroll, Star());
        if (_compact)
            AddRow(detail, Button("Full history ↗", () => OpenLargeRequested?.Invoke(), tint: ChatTint), GridLength.Auto);
        else if (run.Provider == "codex")
            AddRow(detail, Button(_showTools ? "Hide tool calls" : "Show tool calls", () => { _showTools = !_showTools; Render(preserveScroll: true); }, tint: ChatTint), GridLength.Auto);
        _ = LoadTimeline(run, steps);
        return detail;
    }

    private async Task LoadTimeline(OrchestraRun run, StackPanel target)
    {
        _historyLoad?.Cancel();
        var load = new CancellationTokenSource();
        _historyLoad = load;
        try
        {
            var history = await _data.ReadHistoryAsync(run, load.Token);
            if (load.IsCancellationRequested) return;
            var visible = history.Where(step => _showTools || !step.Kind.StartsWith("Tool ", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (visible.Length > _historyLimit)
            {
                var earlier = new OrchestraHistoryEntry("Earlier entries", $"Show {Math.Min(50, visible.Length - _historyLimit)} earlier entries", null);
                visible = visible[0].Kind == "Prompt" && visible.Length > _historyLimit + 1
                    ? [visible[0], earlier, .. visible[^_historyLimit..]]
                    : [earlier, .. visible[^_historyLimit..]];
            }
            if (visible.Length == 0)
            {
                target.Children.Clear();
                target.Children.Add(Text(run.Provider == "chat" ? "No report is available for this run" : "No matching Codex history is available", 12, Muted, wrap: true));
                _shownSteps = [];
                return;
            }
            int shared = 0;
            while (shared < _shownSteps.Count && shared < visible.Length && _shownSteps[shared] == visible[shared]) shared++;
            if (target.Children.Count > shared) target.Children.RemoveRange(shared, target.Children.Count - shared);
            FrameworkElement? anchor = null;
            foreach (var step in visible.Skip(shared))
            {
                if (step.Kind == "Earlier entries")
                {
                    target.Children.Add(Button(step.Text, () => { _historyLimit += 50; _ = LoadTimeline(run, target); }, tint: ChatTint));
                    continue;
                }
                var entry = Step(step.Kind, step.Text, step.At);
                target.Children.Add(entry);
                if (_historyAnchor != null && step.Kind.Contains(_historyAnchor, StringComparison.OrdinalIgnoreCase)) anchor ??= entry;
            }
            _shownSteps = visible;
            if (anchor is { } marked) _ = Dispatcher.BeginInvoke(() => { if (marked.IsVisible) marked.BringIntoView(); });
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (load.IsCancellationRequested) return;
            target.Children.Clear();
            target.Children.Add(Text("History is temporarily unavailable", 12, Muted));
            _shownSteps = [];
        }
        finally
        {
            if (ReferenceEquals(_historyLoad, load))
            {
                _historyLoad = null;
                bool reload = _historyPending && !load.IsCancellationRequested;
                _historyPending = false;
                if (reload && IsVisible) _ = LoadTimeline(run, target);
            }
            load.Dispose();
        }
    }

    private static FrameworkElement Step(string kind, string message, DateTimeOffset? at)
    {
        var tint = kind.ToLowerInvariant() switch
        {
            "user" or "prompt" or "request" => ClaudeTint,
            "assistant" or "codex" => CodexTint,
            "chat" or "report" => ChatTint,
            "error" => Rose,
            _ => Muted
        };
        var header = at == null ? Text(kind, 11, tint, bold: true) :
            (FrameworkElement)Horizontal(Number(Time(at), 11, Muted), Text(kind, 11, tint, bold: true));
        var block = Stack(header, Text(message, 12, wrap: true));
        block.Margin = new Thickness(0, 0, 0, 9);
        return block;
    }

    private FrameworkElement BudgetDetails()
    {
        var panel = Stack();
        var budget = _snapshot.Budget;
        if (budget.UpdatedAt is { } at)
            panel.Children.Add(SectionTitle($"Updated {at.ToLocalTime():g}{(budget.Stale ? " · stale" : "")}"));
        if (budget.Claude is { } claude) AddAccount(claude, "Claude", ClaudeTint);
        foreach (var account in budget.Codex) AddAccount(account, $"Codex {account.Name}", CodexTint);
        if (panel.Children.Count == 0) panel.Children.Add(Text("Budget cache is unavailable", 12, Muted));
        var list = Button("List Codex slots", () => OrchestraActions.ListCodexSlots(_snapshot), tint: ChatTint);
        panel.Children.Add(list);
        return panel;

        void AddAccount(OrchestraBudgetAccount account, string label, Brush accent)
        {
            var (pace, tint) = account.Light switch
            {
                "green" => ("On pace", Sage),
                "yellow" => ("Ahead of pace", ClaudeTint),
                "red" => ("Limit reached", Rose),
                _ => ("", Muted)
            };
            var title = Push(Text(label, 14, accent, bold: true), Horizontal(Dot(tint), Text(pace, 12, tint)));
            var windows = Stack(title, BudgetWindow("5-hour window", account.FiveHour, TimeSpan.FromHours(5)),
                BudgetWindow("Week", account.Week, TimeSpan.FromDays(7)));
            if (account.BlockedUntil is { } blocked)
                windows.Children.Add(Text($"Blocked until {blocked.ToLocalTime():g}", 11, Rose));
            var card = Box(windows, new Thickness(10, 8, 10, 8));
            card.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(card);
        }
    }

    private static FrameworkElement BudgetWindow(string label, OrchestraBudgetWindow? window, TimeSpan span)
    {
        string usage = window == null ? "—" : $"{Percent(window)} used";
        if (window?.ResetsAt is not { } reset) return Text($"{label} · {usage}", 12, Muted);
        double elapsed = Math.Clamp(1 - (reset - DateTimeOffset.UtcNow).TotalMinutes / span.TotalMinutes, 0, 1);
        return Push(Text($"{label} · {usage} · {elapsed:P0} elapsed", 12, Muted), Text($"Resets {reset.ToLocalTime():g}", 11, Muted));
    }

    private FrameworkElement QueueDetails()
    {
        var panel = Stack(SectionTitle("QUEUED CHAT MESSAGES"));
        if (_snapshot.Queue.Count == 0) panel.Children.Add(Text("No queued messages", 12, Muted));
        foreach (var item in _snapshot.Queue.Take(_runLimit))
        {
            string worker = _snapshot.Active.FirstOrDefault(r => r.Id == item.WorkerId)?.Title ?? "CoS chat";
            var contents = Stack(Step(worker, item.Text, item.At));
            if (item.At is { } at) contents.Children.Add(Clock(() => $"Waiting {Elapsed(DateTimeOffset.UtcNow - at)}"));
            var card = Box(contents, new Thickness(10, 7, 10, 7));
            card.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(card);
        }

        var attempts = QueueAttempts.OrderByDescending(r => r.Id == _runId).ToArray();
        var title = SectionTitle($"STARTS WITHOUT A CHAT SLOT · {attempts.Length}");
        title.Margin = new Thickness(0, 13, 0, 5);
        panel.Children.Add(title);
        if (attempts.Length == 0) panel.Children.Add(Text($"No start attempts in the last {PeriodLabel}", 12, Muted));
        foreach (var run in attempts.Take(_runLimit))
        {
            var item = Step(Node.Of(run).Name, run.Title, run.EndedAt);
            panel.Children.Add(run.Id == _runId ? Box(item, new Thickness(7), Selected, ChatTint) : item);
        }

        if (attempts.Length > _runLimit || _snapshot.Queue.Count > _runLimit)
            panel.Children.Add(Button("Show more", () => { _runLimit += 40; Render(preserveScroll: true); }, tint: ChatTint));
        return panel;
    }

    private FrameworkElement SupervisorDetails()
    {
        var reviewed = _snapshot.Active.Concat(PeriodRuns)
            .FirstOrDefault(run => run.IsReview || run.Reviews > 0 || !string.IsNullOrEmpty(run.Supervisor));
        if (reviewed == null) return Text("No supervisor reviews in this period", 12, Muted);
        var panel = Stack(SectionTitle("LATEST REVIEW"), Text(reviewed.Title, 16, bold: true),
            Text(reviewed.IsReview ? ExitLabel(reviewed) : $"{reviewed.Supervisor ?? "Supervisor"} · {reviewed.Reviews} reviews · {reviewed.FindingCount} findings", 12, Muted));
        foreach (string finding in reviewed.Findings.Take(5)) panel.Children.Add(Step("Finding", finding, null));
        if (reviewed.Findings.Count == 0 && reviewed.Summary is { Length: > 0 } summary)
            panel.Children.Add(Step("Review", summary, reviewed.EndedAt));
        else if (reviewed.Findings.Count == 0)
            panel.Children.Add(Text("The log contains review counts.", 12, Muted));
        panel.Children.Add(Button("Show reviewed run", () => Select(Node.Of(reviewed), reviewed.Id), tint: ChatTint));
        return panel;
    }

    private FrameworkElement ReportDetails()
    {
        var panel = Stack(SectionTitle("AVAILABLE REPORTS"));
        if (_snapshot.Reports.Count == 0) panel.Children.Add(Text("No CoS reports are currently available", 12, Muted));
        foreach (var report in _snapshot.Reports.Take(_runLimit))
        {
            string label = $"Report · {report.ModifiedAt.ToLocalTime():g}";
            panel.Children.Add(Button(label, () => Select(ReportsNode, report.Id), selected: _runId == report.Id, tint: ChatTint));
        }
        if (_snapshot.Reports.Count > _runLimit)
            panel.Children.Add(Button("Show more reports", () => { _runLimit += 40; Render(preserveScroll: true); }, tint: ChatTint));
        if (_runId is { } id)
        {
            var report = Text("Reading report…", 12, Muted, wrap: true);
            panel.Children.Add(report);
            _ = LoadReport(id, report);
        }
        return panel;
    }

    private async Task LoadReport(string id, TextBlock target)
    {
        var load = new CancellationTokenSource();
        _historyLoad = load;
        try
        {
            var report = await _data.ReadReportAsync(id, load.Token);
            if (!load.IsCancellationRequested) target.Text = report ?? "Report is no longer available";
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!load.IsCancellationRequested) target.Text = "Report is temporarily unavailable";
        }
        finally
        {
            if (ReferenceEquals(_historyLoad, load)) _historyLoad = null;
            load.Dispose();
        }
    }

    private MenuAction[] WorkerActions(Node node, OrchestraRun? run)
    {
        var owner = Window.GetWindow(this);
        var details = new MenuAction("Show runs", () => Select(node, run?.Id));
        var stop = new MenuAction("Stop worker…", run?.IsActive == true ? async () => await OrchestraActions.Stop(run, _data, owner) : null);
        if (node.Kind == "codex") return
        [
            new("Open session in Terminal", run == null ? null : async () => await OrchestraActions.OpenRun(run, _data, owner)),
            new("Open in Codex app", run == null ? null : async () => await OrchestraActions.OpenCodexApp(run, _data, owner)),
            new("Queue a message…", run?.IsActive == true ? async () => await OrchestraActions.QueueCodex(run, _data, owner) : null),
            new("Show diff", run == null ? null : async () => await OrchestraActions.ShowDiff(run, _data, owner)),
            details, stop, new("Sign in again", null)
        ];
        return
        [
            new("Open CoS chat", run == null ? null : async () => await OrchestraActions.OpenRun(run, _data, owner)),
            new("Queue a correction…", run?.IsActive == true ? async () => await OrchestraActions.QueueChat(run, _data, owner) : null),
            new("Show available reports", () => Select(ReportsNode)), details, stop, new("Restart CoS instance", null)
        ];
    }

    private MenuAction[] RunActions(OrchestraRun run) =>
    [
        new("Open in worker tool", async () => await OrchestraActions.OpenRun(run, _data, Window.GetWindow(this))),
        new("Open prompt file", run.PromptFile == null ? null : () => OrchestraActions.OpenPrompt(run)),
        new("Copy log entry", run.EndedAt != null ? () => OrchestraActions.CopyLog(run) : null),
        new("Run again", null)
    ];

    private static TextBlock SectionTitle(string label)
    {
        var text = Text(label, 11, Muted, bold: true);
        text.Margin = new Thickness(0, 0, 0, 5);
        return text;
    }
}
