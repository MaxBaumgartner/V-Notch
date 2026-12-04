using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VNotch.Controls;
using VNotch.Models;
using VNotch.Services;
using VNotch.Services.ControlCenter;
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
    public void TheFaceShowsTheStagesAndTheDrawerEverySetting() => SharedStaTestRunner.RunAsync(async ct =>
    {
        string language = Loc.CurrentLanguage;
        Loc.SetLanguage("en");
        BackgroundTestWindows.EnsureApplicationResources();
        var link = new FakeX11Link();
        using var mouse = new X11Mouse(() => link, _ => Task.CompletedTask);
        var pointer = new FakePointer();
        var view = new ControlCenterView { Page = ControlCenterPage.Peripherals };
        var laptop = new LaptopStatus("balanced", false, null, null, null, true, 1, "#FF0000");
        string? sentColour = null;
        view.AttachPeripherals(mouse, pointer, () => laptop, _ => true, colour => { sentColour = colour; return true; }, () => ["Some Keyboard"]);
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
                         ("Light", ["Effect", "Static", "Colour", "Brightness", "8", "Speed", "Show DPI change", "Blink", "Glow"]),
                         ("Power", ["Sleep after", "30 s", "Deep sleep after", "10 min", "Key response", "8 ms"]),
                         ("Windows", ["Pointer speed", "10", "Pointer precision", "Scroll lines", "3", "Double click", "500 ms", "Swap buttons"]),
                         ("Sens", ["Game", "Valorant", "In-game sens", "1,600 (the mouse's current stage)", "eDPI", "640", "360° turn", "20.4 cm",
                             "Same feel in", "CS2 1.273  ·  Apex 1.273  ·  Overwatch 2 4.242"])
                     })
            {
                SetField(view, "_mousePage", Enum.Parse(Field(view, "_mousePage").GetType(), page));
                SetField(view, "_mouseDrawerKey", "");
                Invoke(view, "BuildMouse");
                window.UpdateLayout();
                // The laptop keyboard's light is asked for off the UI thread.
                for (int i = 0; i < 100 && (int)Field(view, "_laptopKeyboardRead") == 1; i++) await Task.Delay(10);
                window.UpdateLayout();
                foreach (string text in texts) Assert.Contains(text, Drawer());
            }

            // "Mouse | Keyboard" on top; the keyboard has its own face (no drawer), and the mouse's face steps aside.
            var sections = Descendants<TextBlock>((Border)Field(view, "_peripheralSectionSlot")).Select(t => t.Text).ToList();
            Assert.Equal(new[] { "Mouse", "Keyboard" }, sections);
            Invoke(view, "ShowPeripheralSection", Enum.Parse(Field(view, "_peripheralSection").GetType(), "Keyboard"));
            for (int i = 0; i < 100 && (int)Field(view, "_laptopKeyboardRead") == 1; i++) await Task.Delay(10);
            window.UpdateLayout();
            var keyboardFace = (StackPanel)Field(view, "_keyboardFacePanel");
            Assert.Equal((Visibility.Visible, Visibility.Collapsed), (keyboardFace.Visibility, ((StackPanel)Field(view, "_mouseFacePanel")).Visibility));
            var keyboardTexts = Descendants<TextBlock>(keyboardFace).Select(t => t.Text).ToList();
            foreach (string text in new[] { "Some Keyboard  ·  Laptop keyboard", "Repeat delay", "500 ms", "Repeat rate", "30 /s", "5× Shift", "opens Sticky Keys",
                         "Shift held 8 s", "Num Lock 5 s", "Laptop keyboard", "Backlight", "Colour" })
                Assert.Contains(text, keyboardTexts);
            Assert.Equal(0, view.DrawerHeight);
            Invoke(view, "ShowPeripheralSection", Enum.Parse(Field(view, "_peripheralSection").GetType(), "Mouse"));
            window.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, keyboardFace.Visibility);
            Assert.NotNull(Field(view, "_mouseDrawerHost"));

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

    [Fact]
    public void EachButtonCanPlayTheMacroStoredUnderItsOwnSlotButMacroStepsAreNeverSent()
    {
        // The Attack Shark app puts the rear side button (slot 8) on its macro as action 12 00 08.
        var choices = ControlCenterView.MouseButtonChoicesFor(8).ToList();
        int macro = choices.FindIndex(c => c.Action.Action == X11ButtonAction.Macro);
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Macro, 0, 8), choices[macro].Action);
        Assert.Equal(X11ButtonAction.Disabled, choices[macro + 1].Action.Action);
        Assert.Single(choices, c => c.Action.Action == X11ButtonAction.Macro);
        Assert.Equal(new X11ButtonAction(X11ButtonAction.Macro, 0, 3), ControlCenterView.MacroOf(3));

        Assert.DoesNotContain((byte)0x09, (IReadOnlySet<byte>)X11Protocol.Sendable);
        Assert.DoesNotContain((byte)0x10, (IReadOnlySet<byte>)X11Protocol.Sendable);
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
        public void SetKeyDelay(int delay) => _values = _values with { KeyDelay = delay };
        public void SetKeyRate(int rate) => _values = _values with { KeyRate = rate };
        public void SetShortcut(AccessShortcut shortcut, bool on) => _values = shortcut switch
        {
            AccessShortcut.StickyKeys => _values with { StickyKeysShortcut = on },
            AccessShortcut.FilterKeys => _values with { FilterKeysShortcut = on },
            _ => _values with { ToggleKeysShortcut = on }
        };
    }
}
