using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VNotch.Controls;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.Peripherals;
using Xunit;
using static VNotch.Tests.HomeSchoolTabTests;

namespace VNotch.Tests;

/// <summary>
/// This fork's mouse and keyboard tab: it joins an older tab order once, after the Roblox tab, and shows the
/// mouse's stages, polling rate, battery and every setting in the drawer, with Windows' mouse settings next to them.
/// </summary>
[Collection("Localization")]
public sealed class PeripheralsTabTests
{
    [Theory]
    [InlineData("Media,Timer,School", "Media,School", "Media,Timer,School,Roblox,Peripherals", "Media,School,Roblox,Peripherals")]
    [InlineData("Media,School,Roblox", "Media,Roblox", "Media,School,Roblox,Peripherals", "Media,Roblox,Peripherals")]
    public void AnOlderTabOrderGetsTheMouseTabOnceAfterRoblox(string order, string visible, string newOrder, string newVisible)
    {
        var settings = new NotchSettings { NavTabOrder = order, VisibleNavTabs = visible };
        Assert.True(ForkTabs.AddAllOnce(settings));
        Assert.Equal((newOrder, newVisible), (settings.NavTabOrder, settings.VisibleNavTabs));

        // Hidden later in the settings: it stays hidden.
        settings.VisibleNavTabs = visible;
        Assert.False(ForkTabs.AddAllOnce(settings));
        Assert.Equal(visible, settings.VisibleNavTabs);
    }

    [Fact]
    public void WheelStepsFollowTheSensorsSteps()
    {
        Assert.Equal(1650, ControlCenterView.DpiStep(1600, up: true));
        Assert.Equal(10100, ControlCenterView.DpiStep(10000, up: true));
        Assert.Equal(10000, ControlCenterView.DpiStep(10100, up: false));
        Assert.Equal(50, ControlCenterView.DpiStep(50, up: false));
        Assert.Equal(18000, ControlCenterView.DpiStep(18000, up: true));
    }

    [Fact]
    public void TheFaceShowsTheStagesAndTheDrawerEverySetting() => SharedStaTestRunner.RunAsync(async ct =>
    {
        string language = Loc.CurrentLanguage;
        Loc.SetLanguage("en");
        BackgroundTestWindows.EnsureApplicationResources();
        var link = new FakeX11Link();
        using var mouse = new X11Mouse(() => link, _ => Task.CompletedTask);
        var pointer = new FakePointer();
        var view = new ControlCenterView { Page = ControlCenterPage.Peripherals };
        view.AttachPeripherals(mouse, pointer);
        var window = new BackgroundWindow { Width = 584, Height = 700, Left = -20000, Top = -20000, WindowStyle = WindowStyle.None,
            Content = new Grid { Background = Brushes.Black, Children = { view } } };
        try
        {
            await mouse.RefreshAsync();
            link.Raise(0x03, 0x55, 0x40, 0x01, 87);
            window.Show();
            window.UpdateLayout();
            Invoke(view, "BuildMouse");
            await Task.Yield();

            Assert.Equal("1,600", ((TextBlock)Field(view, "_mouseDpi")).Text);
            Assert.Equal("DPI  ·  Stage 2 of 6  ·  1000 Hz", ((TextBlock)Field(view, "_mouseSub")).Text);
            Assert.Equal("87 %", ((TextBlock)Field(view, "_mouseBattery")).Text);
            Assert.Equal("1600 DPI · 87 %", view.CompactStatus);
            Assert.Equal(Visibility.Collapsed, ((TextBlock)Field(view, "_mouseNote")).Visibility);
            var stages = Descendants<TextBlock>((Border)Field(view, "_mouseStagesSlot")).Select(t => t.Text).ToList();
            Assert.Equal(new[] { "800", "1600", "2400", "3200", "5000", "18000" }, stages);

            view.SetDrawerOpen(true);
            window.UpdateLayout();
            List<string> Drawer() => Descendants<TextBlock>((StackPanel)Field(view, "_drawerBody")).Select(t => t.Text).ToList();
            foreach (string text in new[] { "DPI", "Buttons", "Light", "Power", "Windows", "Polling rate", "1000 Hz", "Stage 6", "18,000", "Angle Snap", "Ripple Control" })
                Assert.Contains(text, Drawer());

            foreach (var (page, texts) in new (string, string[])[]
                     {
                         ("Buttons", ["Left", "Left click", "Side front", "Forward", "Side rear", "Back"]),
                         ("Light", ["Effect", "Static", "Colour", "Brightness", "8", "Speed"]),
                         ("Power", ["Sleep after", "30 s", "Deep sleep after", "10 min", "Key response", "8 ms"]),
                         ("Windows", ["Pointer speed", "10", "Pointer precision", "Scroll lines", "3", "Double click", "500 ms", "Swap buttons"])
                     })
            {
                SetField(view, "_mousePage", Enum.Parse(Field(view, "_mousePage").GetType(), page));
                SetField(view, "_mouseDrawerKey", "");
                Invoke(view, "BuildMouse");
                window.UpdateLayout();
                foreach (string text in texts) Assert.Contains(text, Drawer());
            }

            // The mouse asleep: a line says so, and nothing can be changed.
            link.Asleep = true;
            await mouse.RefreshAsync();
            Invoke(view, "BuildMouse");
            Assert.Contains("asleep", ((TextBlock)Field(view, "_mouseNote")).Text);
            Assert.False(mouse.State.CanWrite);
        }
        finally
        {
            window.Close();
            view.Dispose();
            Loc.SetLanguage(language);
        }
    });

    [Fact]
    public void KnownActionsHaveNamesAndTheRestSaysWhatTheyAre()
    {
        string language = Loc.CurrentLanguage;
        Loc.SetLanguage("en");
        try
        {
            Assert.Equal("Close window", ControlCenterView.MouseActionName(new X11ButtonAction(X11ButtonAction.Shortcut, 0x04, 0x3D)));
            Assert.Equal("Shortcut", ControlCenterView.MouseActionName(new X11ButtonAction(X11ButtonAction.Shortcut, 0x01, 0x04)));
            Assert.Equal("Macro", ControlCenterView.MouseActionName(new X11ButtonAction(X11ButtonAction.Macro, 0, 0x01)));
            Assert.Equal("Other (3C)", ControlCenterView.MouseActionName(new X11ButtonAction(X11ButtonAction.ModeKey)));
        }
        finally { Loc.SetLanguage(language); }
    }

    private sealed class FakePointer : IPointerSettings
    {
        private PointerValues _values = new(10, true, 3, 500, false);

        public PointerValues Read() => _values;
        public void SetSpeed(int speed) => _values = _values with { Speed = speed };
        public void SetAcceleration(bool on) => _values = _values with { Acceleration = on };
        public void SetScrollLines(int lines) => _values = _values with { ScrollLines = lines };
        public void SetDoubleClickMs(int ms) => _values = _values with { DoubleClickMs = ms };
        public void SetSwapButtons(bool swap) => _values = _values with { SwapButtons = swap };
    }
}
