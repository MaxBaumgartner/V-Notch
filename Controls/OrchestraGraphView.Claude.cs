using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VNotch.Services;
using VNotch.Services.ClaudeCode;
using VNotch.Services.Orchestra;

namespace VNotch.Controls;

internal sealed partial class OrchestraGraphView
{
    private static readonly Node ClaudeNode = new("claude");
    private static readonly Brush ClaudeWorking = Paint(0xFFD49A82);
    private static readonly Brush ClaudeWaiting = Paint(0xFFD6B07E);
    private static readonly Brush ClaudeDone = Paint(0xFF9BC7BC);
    private readonly ClaudeTokenLedger _claudeLedger = new();
    private IReadOnlyList<ClaudeSession> _claudeSessions = [];
    private (TextBlock Response, TextBlock Tokens)? _claudeTokenRow;
    private ClaudeSessionTokens? _claudeTokens;
    private string? _transcriptResponse;
    private (string Id, string? Path, DateTime? Start, ClaudeSessionStatus Status)? _sampleSession;
    private ClaudeLimitWindow? _sampleLimit;
    private bool _readingClaude;
    private DateTime _nextClaudeRead;

    internal Func<ClaudeLimitWindow?>? ReadClaudeLimit { get; set; }

    internal static Brush ClaudeStatusBrush(ClaudeSessionStatus status) => status switch
    {
        ClaudeSessionStatus.Working => ClaudeWorking,
        ClaudeSessionStatus.Waiting => ClaudeWaiting,
        ClaudeSessionStatus.Done => ClaudeDone,
        _ => Muted
    };

    public void UpdateClaudeSessions(IReadOnlyList<ClaudeSession> sessions)
    {
        _dirty |= !_claudeSessions.Select(Presentation).SequenceEqual(sessions.Select(Presentation));
        _claudeSessions = sessions;
        if (_dirty && IsVisible && !IsMenuOpen) Render(preserveScroll: true);

        static (string, string, string?, ClaudeSessionStatus, string?, string?, DateTime?, DateTime?, string?) Presentation(ClaudeSession s) =>
            (s.Id, s.Cwd, s.Title, s.Status, s.Tool, s.Summary, s.TurnStartedUtc, s.FinishedUtc, s.TranscriptPath);
    }

    private FrameworkElement ClaudeCard()
    {
        var lead = _claudeSessions.FirstOrDefault();
        var run = _snapshot.Active.FirstOrDefault() ?? _snapshot.Runs.FirstOrDefault(r => r.WorkingDirectory != null);
        string? directory = lead?.Cwd ?? run?.WorkingDirectory;
        var body = Stack();
        var button = Button("Open Claude in Terminal", () => OpenClaudeSession(lead, directory), body, surface: true);
        button.ToolTip = lead == null ? "Open Claude in Terminal" : $"{lead.Name} · Open in Terminal";
        var label = Text("Claude", 12, ClaudeTint, bold: true);

        if (lead == null) body.Children.Add(label);
        else
        {
            var tint = ClaudeStatusBrush(lead.Status);
            var time = lead.Status == ClaudeSessionStatus.Done && lead.FinishedUtc is { } finished
                ? Number(finished.ToLocalTime().ToString("t"), 11, Muted)
                : lead.TurnStartedUtc is { } started && lead.Status is ClaudeSessionStatus.Working or ClaudeSessionStatus.Waiting
                    ? Clock(() => ControlCenterView.FormatElapsed(DateTime.UtcNow - started))
                    : Text("", 11, Muted);
            body.Children.Add(Push(label, Horizontal(Dot(tint), Text(ClaudeState(lead), 12, tint, bold: true), time)));
            string title = lead.Title is { Length: > 0 } && lead.Title != lead.Project
                ? $"{lead.Name} · {lead.Project}" : lead.Name;
            body.Children.Add(Text(title, _compact ? 14 : 16, bold: true));
            var response = Text("", 12, Muted);
            var tokens = Number("", 11, Muted);
            body.Children.Add(response);
            body.Children.Add(tokens);
            _claudeTokenRow = (response, tokens);
            ShowClaudeTokens(lead);
        }

        var menu = AttachMenu(button,
            new("Claude sessions", () => Select(ClaudeNode)),
            new("Budget details", () => Select(BudgetNode)),
            new("Show recent commits", () => ClaudeAction(() => OrchestraActions.ShowCommits(directory))),
            new("New session in project", () => ClaudeAction(() => OrchestraActions.StartClaude(directory))));
        var actions = Stack(MenuButton(menu, "Claude actions"));
        if (_claudeSessions.Count > 1)
        {
            int others = _claudeSessions.Count - 1;
            var sessions = Button($"+{others}", () => Select(ClaudeNode), tint: ClaudeTint);
            sessions.ToolTip = "Show Claude sessions";
            actions.Children.Add(sessions);
        }
        var card = Push(button, actions);
        card.MaxWidth = 415;
        card.Margin = new Thickness(4, 0, 4, 0);
        return card;
    }

    private FrameworkElement ClaudeDetails()
    {
        var panel = Stack(SectionTitle($"Claude sessions · {_claudeSessions.Count}"));
        foreach (var session in _claudeSessions)
        {
            var row = Push(Text(session.Name, 13, bold: true),
                Horizontal(Dot(ClaudeStatusBrush(session.Status)), Text(ClaudeState(session), 11, Muted)));
            var button = Button($"Open {session.Name} in Terminal", () => OpenClaudeSession(session, session.Cwd), row, surface: true);
            button.ToolTip = session.Cwd;
            button.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(button);
        }
        if (_claudeSessions.Count == 0) panel.Children.Add(Text("No Claude sessions", 12, Muted));
        return panel;
    }

    private static string ClaudeState(ClaudeSession session) => session.Status switch
    {
        ClaudeSessionStatus.Done => Loc.Get("control.claude.done") + " ✓",
        ClaudeSessionStatus.Idle => Loc.Get("control.claude.idle"),
        _ => Loc.Get(MainWindow.ClaudeStatusKey(session))
    };

    private static void OpenClaudeSession(ClaudeSession? session, string? directory) =>
        ClaudeAction(() => OrchestraActions.OpenClaude(directory, session?.Id, session?.Title));

    private static void ClaudeAction(Func<bool> open)
    {
        if (!open()) MessageBox.Show("The terminal could not be opened.", "Orchestra", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static (string Id, string? Path, DateTime? Start, ClaudeSessionStatus Status) SampleKey(ClaudeSession s) =>
        (s.Id, s.TranscriptPath, s.TurnStartedUtc, s.Status);

    private void ShowClaudeTokens(ClaudeSession session)
    {
        if (_claudeTokenRow is not { } row) return;
        bool matches = _sampleSession == SampleKey(session);
        string? response = session.Summary ?? (matches ? _transcriptResponse : null);
        row.Response.Text = response == null ? "" : string.Join(" ", response.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        row.Response.ToolTip = response;
        row.Response.Visibility = row.Response.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var tokens = matches ? _claudeTokens : null;
        string context = tokens == null ? "–" : FormatTokens(tokens.Context);
        string share = tokens?.TaskLimitPercent is { } percent ? FormatShare(percent) : "–";
        row.Tokens.Text = $"{Loc.Get("control.claude.tokensContext")} {context}   ·   {Loc.Get("control.claude.tokensLimit")} {share}";
        row.Tokens.ToolTip = tokens is { Chat: var chat } ? Loc.Get("control.claude.tokensBreakdown",
            FormatTokens(chat.Input), FormatTokens(chat.CacheWrite), FormatTokens(chat.CacheRead), FormatTokens(chat.Output)) : null;
    }

    private async void RefreshClaudeTokens()
    {
        if (!IsVisible || _claudeTokenRow == null || _readingClaude || _claudeSessions.FirstOrDefault() is not { } lead ||
            lead.TranscriptPath is not { Length: > 0 } path) return;

        var now = DateTime.UtcNow;
        var limit = ReadClaudeLimit?.Invoke();
        if (!(limit?.ResetsAt?.UtcDateTime > now) &&
            _snapshot.Budget.Claude?.FiveHour is { } cached && cached.ResetsAt?.UtcDateTime > now)
            limit = new ClaudeLimitWindow(cached.Used, cached.ResetsAt);

        var key = SampleKey(lead);
        if (_sampleSession == key && _sampleLimit == limit &&
            (now < _nextClaudeRead || (lead.Status == ClaudeSessionStatus.Done && _claudeTokens != null))) return;
        _readingClaude = true;
        try
        {
            var sample = await Task.Run(() =>
                (_claudeLedger.Read(path, lead.TurnStartedUtc, limit, now),
                    lead.Summary == null ? ClaudeTranscript.ReadLastResponse(path) : null));
            _sampleSession = key;
            _sampleLimit = limit;
            _claudeTokens = sample.Item1;
            _transcriptResponse = sample.Item2;
            if (IsVisible && _claudeSessions.FirstOrDefault() is { } current && SampleKey(current) == key)
                ShowClaudeTokens(current);
        }
        catch (Exception ex)
        {
            RuntimeLog.Warn("CLAUDE", $"Token count failed: {ex.Message}");
        }
        finally
        {
            _nextClaudeRead = now.AddSeconds(3);
            _readingClaude = false;
        }
    }

    internal static string FormatTokens(double count)
    {
        var culture = CultureInfo.CurrentCulture;
        count = Math.Max(0, count);
        if (count < 1_000) return Math.Round(count).ToString("0", culture);
        if (count < 100_000) return (count / 1_000).ToString("0.#", culture) + "k";
        if (count < 1_000_000) return (count / 1_000).ToString("0", culture) + "k";
        if (count < 100_000_000) return (count / 1_000_000).ToString("0.#", culture) + "M";
        return (count / 1_000_000).ToString("0", culture) + "M";
    }

    internal static string FormatShare(double percent)
    {
        var culture = CultureInfo.CurrentCulture;
        if (percent < 0.1) return "< " + 0.1.ToString("0.0", culture) + " %";
        return "≈ " + percent.ToString(percent < 10 ? "0.0" : "0", culture) + " %";
    }
}
