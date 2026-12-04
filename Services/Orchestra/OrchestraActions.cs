using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VNotch.Services.AiUsage;
using VNotch.Services.ClaudeCode;
using VNotch.Windows;

namespace VNotch.Services.Orchestra;

internal static class OrchestraActions
{
    private const string Caption = "Orchestra";
    private const string MissingSession = "A matching Codex session has not been found.";

    public static bool OpenClaude(string? directory, string? sessionId = null, string? title = null)
    {
        try
        {
            if (sessionId != null && ClaudeSessionWindow.TryActivate(sessionId, title)) return true;
        }
        catch (Exception ex) when (IsOperationError(ex)) { }

        string resume = Guid.TryParse(sessionId, out var id) ? $" --resume {id:D}" : " --resume";
        return OpenTerminal(directory, "claude" + resume);
    }

    public static bool StartClaude(string? directory) =>
        ExistingDirectory(directory) is { } cwd && OpenTerminal(cwd, "claude");

    public static bool ShowCommits(string? directory) =>
        ExistingDirectory(directory) is { } cwd && OpenTerminal(cwd, "git --no-pager log -12 --oneline");

    public static async Task OpenRun(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            if (run.Provider == "chat")
            {
                bool focused;
                try { focused = FocusChat(run, data.Snapshot); }
                catch (Exception ex) when (IsOperationError(ex)) { focused = false; }
                if (!focused)
                    Notify(owner, $"Chat On Steroids has no visible window for “{run.Title}”.");
                return;
            }

            var session = await data.FindSessionAsync(run);
            if (session == null || !Guid.TryParse(session.Id, out _))
            {
                Notify(owner, MissingSession);
                return;
            }

            // Opening an in-flight rollout as a transcript avoids creating a second writer.
            if (run.IsActive)
            {
                string title = OrchestraParsing.MaskEmails(run.Title) + " · Recent prompts and replies";
                string read = $"Write-Output {Literal(title)}; " +
                    $"Get-Content -LiteralPath {Literal(session.Path)} -Encoding UTF8 -Tail 120 | " + """
                    ForEach-Object {
                        try {
                            $item = (ConvertFrom-Json -InputObject $_ -ErrorAction Stop).payload
                            if ($item.type -eq 'message' -and $item.role -in @('user', 'assistant')) {
                                $parts = $item.content | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.text } }
                                $message = $parts -join [Environment]::NewLine
                                if ($message) {
                                    '{0}: {1}' -f $item.role, ($message -replace '[\p{L}\p{N}.!#$%&''*+/=?^_{}|~-]+@[\p{L}\p{N}.-]+\.[\p{L}\p{N}-]+', '[email hidden]')
                                }
                            }
                        } catch { }
                    }
                    """;
                if (!OpenTerminal(session.WorkingDirectory, read))
                    Notify(owner, "The read-only transcript could not be opened in Windows Terminal.");
                return;
            }

            string? home = data.GetCodexHome(run.Account);
            var launch = CodexCommand("resume", session.Id);
            if (home == null || launch == null || !Directory.Exists(session.WorkingDirectory))
            {
                Notify(owner, "The Codex CLI, slot home or project folder is unavailable.");
                return;
            }
            if (!OpenTerminal(session.WorkingDirectory, $"$env:CODEX_HOME = {Literal(home)}; {CommandText(launch)}"))
                Notify(owner, "Windows Terminal could not resume the Codex session.");
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            Notify(owner, "The run could not be opened.");
        }
    }

    public static async Task OpenCodexApp(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            string? directory = await WorkingDirectory(run, data);
            string? home = data.GetCodexHome(run.Account);
            var start = directory == null ? null : CodexCommand("app", directory);
            if (start == null || home == null)
            {
                Notify(owner, "The Codex CLI, slot home or project folder is unavailable.");
                return;
            }
            start.Environment["CODEX_HOME"] = home;
            start.WorkingDirectory = directory!;
            if (!await RunQuietly(start)) Notify(owner, "The Codex CLI could not open the app.");
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            Notify(owner, "The Codex app could not be opened.");
        }
    }

    public static async Task ShowDiff(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            string? directory = await WorkingDirectory(run, data);
            if (directory == null || !OpenTerminal(directory, "git --no-pager diff --no-ext-diff --no-textconv HEAD --"))
                Notify(owner, "The project folder or Windows Terminal is unavailable.");
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            Notify(owner, "The project diff could not be opened.");
        }
    }

    public static async Task QueueCodex(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            var session = await data.FindSessionAsync(run);
            string? home = data.GetCodexHome(run.Account);
            if (session == null || !Guid.TryParse(session.Id, out _) || home == null)
            {
                Notify(owner, MissingSession);
                return;
            }

            if (ReadMessage(owner, "Queue a Codex message", run.Title) is not { } message) return;
            var start = CodexCommand("queue", "--thread", session.Id, "--message=" + message);
            if (start == null)
            {
                Notify(owner, "The Codex CLI is unavailable.");
                return;
            }
            start.Environment["CODEX_HOME"] = home;
            if (Directory.Exists(session.WorkingDirectory)) start.WorkingDirectory = session.WorkingDirectory;
            bool queued = await RunQuietly(start);
            Notify(owner, queued ? "Message queued for Codex." : "The Codex CLI could not queue the message.");
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            Notify(owner, "The Codex message could not be queued.");
        }
    }

    public static async Task QueueChat(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            if (run.Provider != "chat" || !IsSameWorker(data.GetLiveWorker(run.Id), run))
            {
                Notify(owner, "The chat worker is no longer running.");
                return;
            }
            string script = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "Projekte", "ai", "orchestra", "chat-queue.mjs");
            if (!File.Exists(script))
            {
                Notify(owner, "The Orchestra chat queue command is unavailable.");
                return;
            }
            if (ReadMessage(owner, "Queue a chat correction", run.Title) is not { } message) return;
            if (!IsSameWorker(data.GetLiveWorker(run.Id), run))
            {
                Notify(owner, "The chat worker is no longer running.");
                return;
            }
            var start = new ProcessStartInfo("node.exe");
            start.Environment["ORCHESTRA_STATE_DIR"] = data.DirectoryPath;
            foreach (string arg in new[] { script, "add", "--worker", run.Id, "--text=" + message })
                start.ArgumentList.Add(arg);
            bool queued = await RunQuietly(start);
            Notify(owner, queued ? "Correction queued for the chat worker." : "Orchestra could not queue the correction.");
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            Notify(owner, "The chat correction could not be queued.");
        }
    }

    public static async Task Stop(OrchestraRun run, OrchestraData data, Window? owner = null)
    {
        try
        {
            if (run.IsReview)
            {
                Notify(owner, "The reviewer runs in its parent worker process. Select the parent worker to stop it.");
                return;
            }
            if (!run.IsActive || run.Pid is not { } pid || !IsSameWorker(data.GetLiveWorker(run.Id), run))
            {
                Notify(owner, "The worker is no longer running.");
                return;
            }

            using var process = Process.GetProcessById(pid);
            // Keep the original process handle through confirmation. A reused PID is a different process.
            _ = process.SafeHandle;
            if (!IsWorkerProcess(process, run))
            {
                Notify(owner, "The worker process could not be verified.");
                return;
            }
            string title = OrchestraParsing.MaskEmails(run.Title);
            if (!ConfirmationDialog.Show(owner, $"Stop “{title}” and its child processes?", "Stop worker",
                "Stop", "Cancel", ConfirmationDialog.DialogIcon.Warning, ConfirmationDialog.DialogStyle.Danger)) return;

            bool stopped = await Task.Run(() =>
            {
                if (!IsSameWorker(data.GetLiveWorker(run.Id), run) || !IsWorkerProcess(process, run)) return false;
                process.Kill(entireProcessTree: true);
                return true;
            });
            if (!stopped) Notify(owner, "The worker is no longer running.");
        }
        catch (Exception ex) when (IsOperationError(ex) || ex is AggregateException)
        {
            Notify(owner, "The worker process tree could not be stopped.");
        }
    }

    public static void OpenPrompt(OrchestraRun run, Window? owner = null)
    {
        if (run.PromptFile is not { } file || !Path.IsPathFullyQualified(file) || !File.Exists(file))
        {
            Notify(owner, "A prompt file is unavailable for this run.");
            return;
        }
        var start = new ProcessStartInfo("notepad.exe");
        start.ArgumentList.Add(file);
        if (!Start(start)) Notify(owner, "The prompt file could not be opened.");
    }

    public static void CopyLog(OrchestraRun run, Window? owner = null)
    {
        try
        {
            var data = new
            {
                ts = run.EndedAt,
                provider = run.Provider,
                model = OrchestraParsing.MaskEmails(run.Model),
                title = OrchestraParsing.MaskEmails(run.Title),
                project = OrchestraParsing.MaskEmails(run.Project),
                durationSec = run.Duration.TotalSeconds,
                exit = run.Exit,
                rounds = run.Rounds,
                queued = run.Queued,
                account = run.Account is { } account ? OrchestraParsing.MaskEmails(account) : null,
                chatAccount = run.ChatAccount is { } chatAccount ? OrchestraParsing.MaskEmails(chatAccount) : null,
                fallbackFrom = run.FallbackFrom is { } fallback ? OrchestraParsing.MaskEmails(fallback) : null,
                supervisor = run.Supervisor is { } supervisor ? OrchestraParsing.MaskEmails(supervisor) : null,
                reviews = run.Reviews,
                findings = run.FindingCount
            };
            System.Windows.Clipboard.SetText(JsonSerializer.Serialize(data));
        }
        catch (ExternalException)
        {
            Notify(owner, "The clipboard is unavailable.");
        }
    }

    public static void ListCodexSlots(OrchestraSnapshot snapshot, Window? owner = null) =>
        Notify(owner, snapshot.Slots.Count == 0 ? "No named Codex slots are configured."
            : string.Join(Environment.NewLine, snapshot.Slots.Select(slot => $"Codex {slot.Name}")));

    private static bool FocusChat(OrchestraRun run, OrchestraSnapshot snapshot)
    {
        string? account = run.ChatAccount;
        var instance = account == null
            ? snapshot.CosInstances.Count == 1 ? snapshot.CosInstances[0] : null
            : snapshot.CosInstances.FirstOrDefault(entry => string.Equals(entry.Name, account, StringComparison.OrdinalIgnoreCase));
        if (instance?.ProcessId is not { } pid) return false;

        using var process = Process.GetProcessById(pid);
        string processName = process.ProcessName;
        if (!processName.Contains("steroids", StringComparison.OrdinalIgnoreCase) &&
            !processName.Equals("electron", StringComparison.OrdinalIgnoreCase)) return false;
        IntPtr window = process.MainWindowHandle;
        const int restore = 9;
        if (window == IntPtr.Zero)
        {
            Win32Interop.EnumWindows((candidate, _) =>
            {
                Win32Interop.GetWindowThreadProcessId(candidate, out uint windowPid);
                if (windowPid != (uint)pid) return true;
                var title = new StringBuilder(128);
                Win32Interop.GetWindowText(candidate, title, title.Capacity);
                if (!title.ToString().Equals("Chat On Steroids", StringComparison.OrdinalIgnoreCase)) return true;
                window = candidate;
                return false;
            }, IntPtr.Zero);
        }
        if (window == IntPtr.Zero) return false;
        if (Win32Interop.IsIconic(window) || !Win32Interop.IsWindowVisible(window))
            Win32Interop.ShowWindow(window, restore);
        return Win32Interop.SetForegroundWindow(window);
    }

    private static async Task<string?> WorkingDirectory(OrchestraRun run, OrchestraData data) =>
        ExistingDirectory(run.WorkingDirectory) ??
        (run.Provider == "codex" ? ExistingDirectory((await data.FindSessionAsync(run))?.WorkingDirectory) : null);

    private static string? ExistingDirectory(string? directory) =>
        directory != null && Path.IsPathFullyQualified(directory) && Directory.Exists(directory) ? directory : null;

    private static ProcessStartInfo? CodexCommand(params string[] args)
    {
        string configured = Environment.GetEnvironmentVariable("ORCHESTRA_CODEX_BIN") ?? "";
        var start = CodexAccountUsageReader.FindExecutable(configured);
        if (start == null && Path.IsPathFullyQualified(configured) && File.Exists(configured)
            && Path.GetExtension(configured) is ".js" or ".mjs")
        {
            start = new ProcessStartInfo("node.exe");
            start.ArgumentList.Add(configured);
        }
        if (start == null) return null;
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static bool OpenTerminal(string? directory, string command)
    {
        var start = new ProcessStartInfo("wt.exe");
        foreach (string arg in new[] { "-w", "new", "new-tab" }) start.ArgumentList.Add(arg);
        if (ExistingDirectory(directory) is { } cwd)
        {
            start.WorkingDirectory = cwd;
            start.ArgumentList.Add("-d");
            start.ArgumentList.Add(cwd);
        }
        foreach (string arg in new[] { "powershell.exe", "-NoProfile", "-NoExit", "-EncodedCommand", Encode(command) })
            start.ArgumentList.Add(arg);
        return Start(start);
    }

    private static string CommandText(ProcessStartInfo start) =>
        "& " + string.Join(" ", start.ArgumentList.Prepend(start.FileName).Select(Literal));

    private static string Literal(string value) =>
        $"([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{Encode(value)}')))";

    private static string Encode(string value) => Convert.ToBase64String(Encoding.Unicode.GetBytes(value));

    private static bool Start(ProcessStartInfo start)
    {
        try
        {
            using var process = Process.Start(start);
            return process != null;
        }
        catch (Exception ex) when (IsOperationError(ex)) { return false; }
    }

    private static async Task<bool> RunQuietly(ProcessStartInfo start)
    {
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start);
        if (process == null) return false;
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null), process.WaitForExitAsync());
        return process.ExitCode == 0;
    }

    private static bool IsSameWorker(OrchestraRun? current, OrchestraRun expected) =>
        current != null && current.Pid == expected.Pid && current.StartedAt == expected.StartedAt &&
        current.Provider == expected.Provider;

    private static bool IsWorkerProcess(Process process, OrchestraRun run) =>
        !process.HasExited && process.ProcessName.Equals("node", StringComparison.OrdinalIgnoreCase) &&
        process.StartTime.ToUniversalTime() <= run.StartedAt.UtcDateTime;

    private static bool IsOperationError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException
            or ArgumentException or NotSupportedException;

    private static string? ReadMessage(Window? owner, string title, string runTitle)
    {
        var dialog = ConfirmationDialog.Create(owner, OrchestraParsing.MaskEmails(runTitle),
            new ConfirmationDialog.DialogOptions(title, "Queue message", "Cancel", ConfirmationDialog.DialogIcon.Question));
        var entry = new TextBox
        {
            FontFamily = dialog.FontFamily,
            FontSize = 14,
            Foreground = UiPalette.PrimaryBrush,
            CaretBrush = UiPalette.PrimaryBrush,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            MinHeight = 46,
            MaxHeight = 200,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        System.Windows.Automation.AutomationProperties.SetName(entry, "Message");
        dialog.DetailCard.Child = entry;
        dialog.DetailCard.Visibility = Visibility.Visible;
        dialog.ConfirmButton.IsEnabled = false;
        entry.TextChanged += (_, _) => dialog.ConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        dialog.Loaded += (_, _) => Keyboard.Focus(entry);
        dialog.ShowDialog();
        return dialog.Confirmed && !string.IsNullOrWhiteSpace(entry.Text) ? entry.Text.Trim() : null;
    }

    private static void Notify(Window? owner, string message)
    {
        message = OrchestraParsing.MaskEmails(message);
        if (owner?.IsVisible == true)
            MessageBox.Show(owner, message, Caption, MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show(message, Caption, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
