using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VNotch.Controllers;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.ClaudeCode;
using Xunit;
using static VNotch.Tests.MusicMotionTests;

namespace VNotch.Tests;

[Collection("Localization")]
public sealed class OrchestraClaudeSessionTests
{
    [Fact]
    public void ClaudeHooksDriveTheCompactPillAndGraph() => SharedStaTestRunner.RunAsync(async ct =>
    {
        await using var fixture = Create();
        using var transcript = new TemporaryTranscript();
        var window = fixture.Window;
        Field<NotchSettings>(window, "_settings").PlayClaudeSounds = false;
        var tracker = Field<ClaudeSessionTracker>(window, "_claudeTracker");
        var coordinator = Field<NotchTransitionCoordinator>(window, "_transitionCoordinator");
        Field<ClaudeUsageClient>(window, "_claudeUsage").Latest =
            new ClaudeLimits(new ClaudeLimitWindow(35, DateTimeOffset.UtcNow.AddHours(4)), null);
        bool reduced = AnimationConfig.ReduceMotion;
        try
        {
            AnimationConfig.SetReduceMotion(true);
            window.SetDebugViewLock(true);
            window.Left = window.Top = -20000;
            window.ShowActivated = false;
            window.Show();
            window.Left = window.Top = -20000;
            await WaitFor(NotchView.Compact);

            await tracker.HandleHookAsync(new JsonObject
            {
                ["hook_event_name"] = "SessionStart", ["session_id"] = "second", ["cwd"] = @"C:\work\Notes"
            });
            await Hook("UserPromptSubmit");
            await WpfFrameWaiter.UntilAsync(() => window.OrchestraLive.IsVisible && window.OrchestraLiveStatus.Text.Length > 0,
                "Orchestra running pill", ct);
            Assert.Equal(Loc.Get("claude.status.thinking"), window.OrchestraLiveStatus.Text);
            Assert.Equal(NotchView.Orchestra, Invoke(window, "DetermineTargetExpandedView"));
            window.UpdateLayout();
            var elapsed = window.OrchestraLiveElapsed;
            var elapsedBounds = elapsed.TransformToAncestor(window.NotchBorder).TransformBounds(new Rect(elapsed.RenderSize));
            Assert.InRange(elapsedBounds.Right, 1, window.NotchBorder.ActualWidth - 1);
            Capture(window.NotchWrapper, "working-pill");

            Invoke(window, "ExpandNotch", null, null, NotchView.Compact);
            await WaitFor(NotchView.Orchestra);
            await WpfFrameWaiter.UntilAsync(() => Labels(window.OrchestraContent).Any(t => t.Contains("Context 307k")),
                "Claude transcript context", ct);
            Assert.Contains("Rückblick auf gestern · AI", Labels(window.OrchestraContent));
            Assert.Contains("The previous checks passed.", Labels(window.OrchestraContent));
            var stats = Assert.Single(Labels(window.OrchestraContent), t => t.Contains("Context 307k"));
            Assert.Contains("of 5-h limit", stats);
            Assert.DoesNotContain("–", stats);
            Capture(window.NotchBorder, "working-panel");

            var sessions = Assert.Single(Visuals(window.OrchestraContent).OfType<Button>(), b =>
                AutomationProperties.GetName(b) == "+1");
            sessions.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Assert.Contains("Claude sessions · 2", Labels(window.OrchestraContent));
            Assert.Contains("Notes", Labels(window.OrchestraContent));
            Capture(window.NotchBorder, "session-details");
            var back = Assert.Single(Visuals(window.OrchestraContent).OfType<Button>(), b =>
                AutomationProperties.GetName(b) == "Back to Orchestra");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            window.SetDebugViewLock(false);
            Assert.True(coordinator.RequestView(NotchView.Compact, "Orchestra test"));
            window.SetDebugViewLock(true);
            await WaitFor(NotchView.Compact);
            await Hook("Stop", "The build and targeted tests passed.");
            await WpfFrameWaiter.UntilAsync(() => window.ClaudeNotification.IsVisible && window.ClaudeNotificationStatus.Text == "Done ✓",
                "Orchestra done pill", ct);
            Capture(window.NotchWrapper, "done-pill");
            Assert.Equal(true, Invoke(window, "TryHandleNotificationTap"));
            await WaitFor(NotchView.Orchestra);
            await WpfFrameWaiter.UntilAsync(() => Labels(window.OrchestraContent).Contains("Done ✓"),
                "finished Claude node", ct);
            Assert.Contains("The build and targeted tests passed.", Labels(window.OrchestraContent));
            await WpfFrameWaiter.UntilAsync(() => Labels(window.OrchestraContent).Any(t => t.Contains("Context 307k")),
                "finished Claude transcript context", ct);
            Capture(window.NotchBorder, "done-panel");
        }
        finally { AnimationConfig.SetReduceMotion(reduced); }

        Task<string> Hook(string name, string? reply = null) => tracker.HandleHookAsync(new JsonObject
        {
            ["hook_event_name"] = name, ["session_id"] = "orchestra-claude-test", ["cwd"] = @"C:\work\AI",
            ["transcript_path"] = transcript.Path, ["prompt"] = "Check yesterday's work",
            ["last_assistant_message"] = reply
        });

        Task WaitFor(NotchView view) => WpfFrameWaiter.UntilAsync(() =>
            Field<bool>(window, "_isStartupLayoutReady") && coordinator.CurrentView == view && !coordinator.IsTransitionActive,
            $"{view} settled", ct);
    });

    private static IEnumerable<string> Labels(DependencyObject root) => Visuals(root).OfType<TextBlock>().Select(t => t.Text);

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Visuals(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Capture(FrameworkElement element, string name)
    {
        if (Environment.GetEnvironmentVariable("VNOTCH_QA_ARTIFACT_DIR") is not { Length: > 0 } directory) return;
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * 2),
            (int)Math.Ceiling(element.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        var bounds = new Rect(element.RenderSize);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(element)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds,
                Stretch = Stretch.None
            }, null, bounds);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(directory);
        using var file = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(file);
    }

    private sealed class TemporaryTranscript : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vnotch-orchestra-{Guid.NewGuid():N}.jsonl");

        public TemporaryTranscript()
        {
            string at = DateTime.UtcNow.AddMinutes(-1).ToString("O");
            File.WriteAllLines(Path, [
                """{"type":"custom-title","customTitle":"Rückblick auf gestern"}""",
                $$"""{"type":"assistant","timestamp":"{{at}}","message":{"id":"a","content":[{"type":"text","text":"The previous checks passed."}],"usage":{"input_tokens":1000,"cache_read_input_tokens":306000,"output_tokens":30} } }""",
                $$"""{"type":"assistant","isSidechain":true,"timestamp":"{{at}}","message":{"id":"b","content":[{"type":"text","text":"Worker text"}] } }"""
            ]);
        }

        public void Dispose() => File.Delete(Path);
    }
}
