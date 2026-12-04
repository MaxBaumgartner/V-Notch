using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using VNotch.Services;
using VNotch.Services.ControlCenter;
using VNotch.Services.Peripherals;

namespace VNotch.Controls;

/// <summary>
/// The mouse and keyboard tab: one tab for both, neither in front, switched by "Mouse | Keyboard" at its top. Mouse:
/// the Attack Shark X11's active DPI with its stages to pick from, the polling rate and the battery on the face, every
/// setting of the mouse (DPI, buttons, light, power) and Windows' mouse settings in the drawer. Keyboard: the laptop
/// keyboard's light and Windows' key repeat, all on the face. Changes go to a device only when the user makes them,
/// one at a time and confirmed.
/// </summary>
public partial class ControlCenterView
{
    // Every read holds up the mouse's movement for a moment (it goes over the radio): the tab reads only what it shows,
    // once, and only while the pointer rests (the hand is off the mouse, so nobody feels it); it asks again only while
    // the mouse does not answer.
    private static readonly TimeSpan MouseRetryInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan MouseStillFor = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan MouseStillCheck = TimeSpan.FromMilliseconds(100);
    private static readonly Color MouseViolet = Color.FromRgb(0x9C, 0x8C, 0xF2);
    private static readonly Brush MouseInk = Frozen("#B7ACFF");
    private static readonly Brush MouseQuiet = Frozen("#59FFFFFF");
    private static readonly Brush MouseFillBrush = Frozen("#6E9C8CF2");
    private const double MouseSliderWidth = 300, MouseSliderHeight = 24, MouseLabelWidth = 128;

    private enum MousePage { Dpi, Buttons, Light, Power, Windows, Sens }

    private enum PeripheralSection { Mouse, Keyboard }

    private PeripheralSection _peripheralSection = PeripheralSection.Mouse;
    private StackPanel _mouseFacePanel = null!, _keyboardFacePanel = null!;
    private Border _peripheralSectionSlot = null!;
    // Where the rows being built go: the drawer's page or the keyboard face.
    private StackPanel _mouseRows = new();
    private string _keyboardKey = "", _peripheralSectionKey = "";

    private X11Mouse? _mouse;
    private IPointerSettings? _pointer;
    private DispatcherTimer? _mouseTimer, _mouseStillRead;
    private int _mouseSliding;
    private Win32Interop.POINT _mouseCursor;
    private DateTime _mouseCursorSince;
    private readonly StackPanel _mouseSection = new();
    private TextBlock _mouseHeading = null!, _mouseDpi = null!, _mouseSub = null!, _mouseNote = null!, _mouseBattery = null!,
        _mouseBatterySub = null!;
    private Ellipse _mouseLive = null!;
    private Border _mouseBatteryFill = null!;
    private Border _mouseStagesSlot = null!;
    private StackPanel? _mouseDrawerHost;
    private MousePage _mousePage = MousePage.Dpi;
    private int _mouseOpenButton;
    private string _mouseStagesKey = "", _mouseDrawerKey = "";

    // The laptop's own keyboard light, through the OMEN helper (blocking calls: always off the UI thread).
    private Func<LaptopStatus?> _laptopRead = LaptopControl.Read;
    private Func<bool, bool> _laptopLight = LaptopControl.SetKeyboardLight;
    private Func<string, bool> _laptopColour = LaptopControl.SetKeyboardColor;
    private LaptopStatus? _laptopKeyboard;
    private int _laptopKeyboardRead;
    private Func<IReadOnlyList<string>> _keyboardNames = () => HidDevices.KeyboardNames([X11Protocol.VendorId]);
    private IReadOnlyList<string>? _keyboardNameList;
    private int _mouseOpenStage;

    internal void AttachPeripherals(X11Mouse mouse, IPointerSettings pointer, Func<LaptopStatus?>? laptopRead = null,
        Func<bool, bool>? laptopLight = null, Func<string, bool>? laptopColour = null, Func<IReadOnlyList<string>>? keyboardNames = null)
    {
        if (keyboardNames != null) _keyboardNames = keyboardNames;
        if (laptopRead != null) _laptopRead = laptopRead;
        if (laptopLight != null) _laptopLight = laptopLight;
        if (laptopColour != null) _laptopColour = laptopColour;
        _mouse = mouse;
        _pointer = pointer;
        MountCompactPage();
        _compactPage.Children.Add(_mouseSection);
        MountMouseFace();
        mouse.Changed += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, BuildMouse);
        _mouseTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = MouseRetryInterval };
        _mouseTimer.Tick += (_, _) =>
        {
            if (_mouse.State is not { Found: true, Answering: true }) ReadMouseWhenStill();
        };
        _mouseStillRead = new DispatcherTimer(DispatcherPriority.Background) { Interval = MouseStillCheck };
        _mouseStillRead.Tick += (_, _) =>
        {
            bool known = Win32Interop.GetCursorPos(out var cursor);
            if (known && (cursor.X != _mouseCursor.X || cursor.Y != _mouseCursor.Y))
            {
                _mouseCursor = cursor;
                _mouseCursorSince = DateTime.UtcNow;
                return;
            }
            if (known && DateTime.UtcNow - _mouseCursorSince < MouseStillFor) return;
            _mouseStillRead.Stop();
            RefreshMouse();
        };
    }

    /// <summary>Reads what the tab shows as soon as the pointer has rested a moment (at once if nothing is missing).</summary>
    private void ReadMouseWhenStill()
    {
        if (_mouseStillRead == null || _mouseStillRead.IsEnabled) return;
        Win32Interop.GetCursorPos(out _mouseCursor);
        _mouseCursorSince = DateTime.UtcNow;
        _mouseStillRead.Start();
    }

    private void OnPeripheralsVisibleChanged(bool visible)
    {
        if (_mouse == null) return;
        if (visible)
        {
            _mouseDrawerKey = "";
            BuildMouse();
            ReadMouseWhenStill();
            _mouseTimer?.Start();
            return;
        }
        _mouseStillRead?.Stop();
        // Nothing is being dragged once the tab is gone; a count left over would keep it from ever reading again.
        _mouseSliding = 0;
        _mouseOpenStage = 0;
        _laptopKeyboardRead = 0;
        _keyboardNameList = null;
        _mouseTimer?.Stop();
        _mouseOpenButton = 0;
    }

    /// <summary>What the face and the drawer's page show, read from the mouse if not read yet.</summary>
    private static X11Parts MousePagePart(MousePage page) => page switch
    {
        MousePage.Buttons => X11Parts.Buttons,
        MousePage.Light or MousePage.Power => X11Parts.Lighting,
        _ => X11Parts.None
    };

    /// <summary>Loads what the tab shows now and was not read yet; nothing goes to the mouse when all of it is there.</summary>
    private async void RefreshMouse()
    {
        if (_mouse == null || _disposed || _mouseSliding > 0) return;
        try
        {
            await _mouse.LoadAsync(X11Parts.Face | MousePagePart(_mousePage));
        }
        catch (Exception ex)
        {
            // An async void: anything that escapes here would end the whole app.
            RuntimeLog.Error("MOUSE", ex, "Mouse refresh failed");
        }
    }

    private void MountMouseFace()
    {
        _mouseLive = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        _mouseHeading = SchoolText("", 12);
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Children = { _mouseLive, _mouseHeading } };
        _mouseDpi = SchoolText("", 52, CompactInk, FontWeights.DemiBold);
        _mouseDpi.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _mouseDpi.LineHeight = 57;
        Typography.SetNumeralAlignment(_mouseDpi, FontNumeralAlignment.Tabular);
        _mouseSub = SchoolText("", 14);
        var copy = new StackPanel { Margin = new Thickness(0, 2, 14, 0), Children = { heading, _mouseDpi, _mouseSub } };

        _mouseBattery = SchoolText("", 26, CompactInk, FontWeights.SemiBold);
        Typography.SetNumeralAlignment(_mouseBattery, FontNumeralAlignment.Tabular);
        _mouseBatterySub = SchoolText("", 12);
        _mouseBatteryFill = new Border { CornerRadius = new CornerRadius(3), Background = MouseInk, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        var bar = new Grid
        {
            Height = 6, Margin = new Thickness(0, 8, 0, 6),
            Children = { new Border { CornerRadius = new CornerRadius(3), Background = CompactTrack }, _mouseBatteryFill }
        };
        var batteryCard = new Border
        {
            Width = 176, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0), Background = SchoolTile,
            BorderBrush = SchoolRim, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 10),
            Child = new StackPanel { Children = { SchoolText(Say("Akku", "Battery"), 12), _mouseBattery, bar, _mouseBatterySub } }
        };
        _mouseStagesSlot = new Border { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        _mouseNote = SchoolText("", 13);
        _mouseNote.Margin = new Thickness(0, 10, 0, 0);
        _mouseNote.TextWrapping = TextWrapping.Wrap;
        _mouseFacePanel = new StackPanel { Margin = new Thickness(4, 0, 4, 3), Children = { SchoolColumns(copy, batteryCard), _mouseStagesSlot, _mouseNote } };
        _keyboardFacePanel = new StackPanel { Margin = new Thickness(4, 2, 4, 3), Visibility = Visibility.Collapsed };
        _peripheralSectionSlot = new Border { Margin = new Thickness(4, 0, 4, 12), HorizontalAlignment = HorizontalAlignment.Left };
        _mouseSection.Children.Add(_peripheralSectionSlot);
        _mouseSection.Children.Add(_mouseFacePanel);
        _mouseSection.Children.Add(_keyboardFacePanel);
        ControlScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetMoodColors(MouseViolet, Lift(MouseViolet, .2), Color.FromRgb(0x6E, 0x7F, 0xD6));
    }

    private void BuildMouse()
    {
        if (_disposed || _mouse == null) return;
        var state = _mouse.State;
        bool settings = state.Dpi != null;
        bool keyboard = _peripheralSection == PeripheralSection.Keyboard;
        PaintPeripheralSections();
        _mouseFacePanel.Visibility = keyboard ? Visibility.Collapsed : Visibility.Visible;
        _keyboardFacePanel.Visibility = keyboard ? Visibility.Visible : Visibility.Collapsed;
        _mouseLive.Fill = state.Answering ? MouseInk : MouseQuiet;
        _mouseHeading.Text = "Attack Shark X11" + (state.Found ? $"  ·  {(state.Wired ? Say("Kabel", "Cable") : "2,4 GHz")}" : "");

        if (state.Dpi is { } dpi)
        {
            int stage = dpi.CurrentStage;
            var stages = dpi.ActiveStages;
            _mouseDpi.Text = stages.Contains(stage) ? dpi.Dpi(stage).ToString("N0", Loc.GetCulture()) : "–";
            int position = Math.Max(0, stages.ToList().IndexOf(stage)) + 1;
            string rate = state.Polling is { } polling ? $"  ·  {polling.Rate} Hz" : "";
            _mouseSub.Text = $"DPI  ·  {Say($"Stufe {position} von {stages.Count}", $"Stage {position} of {stages.Count}")}{rate}";
        }
        else
        {
            _mouseDpi.Text = "–";
            _mouseSub.Text = "DPI";
        }

        if (state.Battery is { } battery)
        {
            _mouseBattery.Text = $"{battery} %";
            _mouseBatteryFill.Width = 152 * Math.Clamp(battery, 0, 100) / 100.0;
            _mouseBatteryFill.Background = battery <= 15 && !state.Charging ? Frozen("#FF6B6B") : MouseInk;
            _mouseBatterySub.Text = state.Charging ? Say("Lädt", "Charging") : Say($"Profil {state.ProfileId}", $"Profile {state.ProfileId}");
        }
        else
        {
            _mouseBattery.Text = "–";
            _mouseBatteryFill.Width = 0;
            _mouseBatterySub.Text = state.Found ? Say("Kommt mit der nächsten Meldung", "Comes with the next report") : "";
        }

        PaintMouseStages(state);
        _mouseNote.Text = MouseNote(state);
        _mouseNote.Visibility = _mouseNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetCompactStatus(settings && state.Dpi!.ActiveStages.Contains(state.Dpi.CurrentStage)
            ? $"{state.Dpi.Dpi(state.Dpi.CurrentStage)} DPI" + (state.Battery is { } b ? $" · {b} %" : "")
            : "");
        if (_backdrop != null) _backdrop.Intensity = state.Answering ? .32 : .22;

        if (_mouseSliding == 0 && keyboard) FillKeyboardFace();
        else if (_mouseSliding == 0)
        {
            string key = MouseDrawerKey(state);
            if (key != _mouseDrawerKey)
            {
                bool first = _mouseDrawerHost == null;
                _mouseDrawerKey = key;
                if (first) AddDrawer(ComposeMouseDrawer());
                FillMouseDrawer();
                if (!first) RefitDrawer();
            }
        }
        ContentHeightChanged?.Invoke();
    }

    /// <summary>"Mouse | Keyboard" at the top of the tab, in the app's language.</summary>
    private void PaintPeripheralSections()
    {
        string key = $"{Loc.CurrentLanguage}|{_peripheralSection}";
        if (key == _peripheralSectionKey) return;
        _peripheralSectionKey = key;
        _peripheralSectionSlot.Child = Segmented([Say("Maus", "Mouse"), Say("Tastatur", "Keyboard")], (int)_peripheralSection,
            index => ShowPeripheralSection((PeripheralSection)index)).Root;
    }

    /// <summary>Switches between the mouse (face and drawer) and the keyboard (face only).</summary>
    private void ShowPeripheralSection(PeripheralSection section)
    {
        if (section == _peripheralSection) return;
        _peripheralSection = section;
        _mouseOpenButton = _mouseOpenStage = 0;
        if (section == PeripheralSection.Keyboard)
        {
            RemoveCompactDrawer();
            _mouseDrawerHost = null;
        }
        _mouseDrawerKey = _keyboardKey = "";
        _peripheralSectionKey = "";
        BuildMouse();
        if (section == PeripheralSection.Mouse) ReadMouseWhenStill();
    }

    private void FillKeyboardFace()
    {
        string key = string.Join("|", Loc.CurrentLanguage, _laptopKeyboardRead, _laptopKeyboard, _pointer?.Read());
        if (key == _keyboardKey) return;
        _keyboardKey = key;
        _keyboardFacePanel.Children.Clear();
        _mouseRows = _keyboardFacePanel;
        FillKeyboardPage();
    }

    private static string MouseNote(X11State state)
    {
        if (!state.Found) return Say("Empfänger nicht gefunden – steckt der 2,4-GHz-Empfänger oder das Kabel?",
            "Receiver not found – is the 2.4 GHz receiver or the cable plugged in?");
        if (state.Problem == X11Problem.ButtonsDiffer) return Say("Die Tasten kamen anders zurück als erwartet. Bitte in der Attack-Shark-App prüfen; Tasten werden hier nur noch angezeigt.",
            "The buttons read back differently than expected. Please check them in the Attack Shark app; here they are only shown from now on.");
        if (state.Problem == X11Problem.NotConfirmed) return Say("Die Maus hat die Änderung nicht bestätigt.", "The mouse did not confirm the change.");
        if (!state.Answering && !state.Loading) return Say("Die Maus antwortet nicht – sie schläft. Kurz bewegen, dann lädt alles.",
            "The mouse does not answer – it is asleep. Move it briefly and everything loads.");
        if (state.Wired) return Say("Über Kabel werden die Einstellungen nur angezeigt; ändern geht über den 2,4-GHz-Empfänger.",
            "On the cable the settings are only shown; changes go through the 2.4 GHz receiver.");
        return "";
    }

    /// <summary>The active stages as a segmented control: a tap makes that stage the mouse's current one.</summary>
    private void PaintMouseStages(X11State state)
    {
        if (state.Dpi is not { } dpi)
        {
            _mouseStagesSlot.Child = null;
            _mouseStagesKey = "";
            return;
        }
        var stages = dpi.ActiveStages;
        string key = string.Join(",", stages.Select(s => $"{s}={dpi.Dpi(s)}")) + $"|{dpi.CurrentStage}|{state.CanWrite}";
        if (key == _mouseStagesKey) return;
        _mouseStagesKey = key;
        var labels = stages.Select(s => dpi.Dpi(s).ToString(Loc.GetCulture())).ToList();
        var segment = Segmented(labels, Math.Max(0, stages.ToList().IndexOf(dpi.CurrentStage)), index => MouseChange(m => m.SelectStageAsync(stages[index]))).Root;
        LockUnless(segment, state.CanWrite);
        _mouseStagesSlot.Child = segment;
    }

    // The sensitivity page is rebuilt only for what it shows, so typing in it is never interrupted by a rebuild.
    private string MouseDrawerKey(X11State state) => _mousePage == MousePage.Sens
        ? string.Join("|", Loc.CurrentLanguage, _mousePage, _sensGame, SensDpi(state))
        : string.Join("|", Loc.CurrentLanguage, _mousePage, _mouseOpenButton, _mouseOpenStage,
        state.CanWrite, state.Answering, state.Loading, _laptopKeyboardRead, _laptopKeyboard,
        state.ButtonsEditable, state.Dpi?.ToReport() is { } d ? Convert.ToHexString(d) : "", state.Lighting?.ToReport() is { } l ? Convert.ToHexString(l) : "",
        state.Polling?.Rate, state.Buttons?.ToReport() is { } b ? Convert.ToHexString(b) : "", _pointer?.Read());

    private StackPanel ComposeMouseDrawer()
    {
        var pages = new[] { "DPI", Say("Tasten", "Buttons"), Say("Licht", "Light"), Say("Energie", "Power"), "Windows", "Sens" };
        var tabs = Segmented(pages, (int)_mousePage, index =>
        {
            _mousePage = (MousePage)index;
            _mouseOpenButton = 0;
            _mouseDrawerKey = "";
            BuildMouse();
            ReadMouseWhenStill();
        }).Root;
        tabs.Margin = new Thickness(0, 0, 0, 10);
        _mouseDrawerHost = new StackPanel();
        return new StackPanel { Margin = new Thickness(4, 0, 4, 2), Children = { tabs, _mouseDrawerHost } };
    }

    private void FillMouseDrawer()
    {
        if (_mouseDrawerHost == null || _mouse == null) return;
        var state = _mouse.State;
        _mouseDrawerHost.Children.Clear();
        _mouseRows = _mouseDrawerHost;
        switch (_mousePage)
        {
            case MousePage.Dpi: FillMouseDpi(state); break;
            case MousePage.Buttons: FillMouseButtons(state); break;
            case MousePage.Light: FillMouseLight(state); break;
            case MousePage.Power: FillMousePower(state); break;
            case MousePage.Windows: FillPointerPage(); break;
            case MousePage.Sens: FillSensPage(state); break;
        }
    }

    #region Drawer pages

    private void FillMouseDpi(X11State state)
    {
        if (state.Dpi is not { } dpi) { MouseEmpty(); return; }
        if (state.Polling is { } polling)
        {
            var rates = X11PollingSettings.Rates;
            var segment = Segmented(rates.Select(r => $"{r} Hz").ToList(), Math.Max(0, rates.ToList().IndexOf(polling.Rate)),
                index => MouseChange(m => m.SetPollingRateAsync(rates[index]))).Root;
            LockUnless(segment, state.CanWrite);
            MouseRow(Say("Abfragerate", "Polling rate"), segment);
        }
        foreach (int stage in dpi.ActiveStages)
        {
            var (r, g, b) = dpi.Colour(stage);
            int at = stage;
            // The stage's colour (shown on a DPI change and by the DPI light effects): a tap opens the colours.
            var dot = new Border
            {
                Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
                BorderBrush = _mouseOpenStage == stage ? CompactInk : Frozen("#40FFFFFF"), BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = state.CanWrite ? Cursors.Hand : null,
                ToolTip = Say("Farbe der Stufe", "The stage's colour")
            };
            if (state.CanWrite)
                dot.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _mouseOpenStage = _mouseOpenStage == at ? 0 : at;
                    _mouseDrawerKey = "";
                    BuildMouse();
                };
            var slider = MouseSlider(dpi.Dpi(stage), X11Protocol.MinDpi, X11Protocol.MaxDpi, logarithmic: true,
                snap: v => X11Protocol.SnapDpi((int)Math.Round(v)),
                format: v => v.ToString("N0", Loc.GetCulture()), commit: v => MouseChange(m => m.SetDpiAsync(at, (int)v)), enabled: state.CanWrite);
            var label = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, SchoolText(Say($"Stufe {Ordinal(dpi, stage)}", $"Stage {Ordinal(dpi, stage)}"), 13, CompactInk) } };
            MouseRow(label, slider);
            if (_mouseOpenStage == stage && state.CanWrite)
            {
                var colours = ColourSwatches((r, g, b), colour =>
                {
                    _mouseOpenStage = 0;
                    MouseChange(m => m.SetStageColourAsync(at, colour.R, colour.G, colour.B));
                });
                colours.Margin = new Thickness(MouseLabelWidth, 0, 0, 10);
                _mouseRows.Children.Add(colours);
            }
        }
        MouseSwitchRow("Angle Snap", Say("Gerade Linien begradigen", "Straightens near-straight lines"), dpi.AngleSnap, state.CanWrite,
            on => MouseChange(m => m.SetAngleSnapAsync(on)));
        MouseSwitchRow("Ripple Control", Say("Glättet Zittern bei hoher DPI", "Smooths jitter at high DPI"), dpi.RippleControl, state.CanWrite,
            on => MouseChange(m => m.SetRippleControlAsync(on)));

        static int Ordinal(X11DpiSettings dpi, int stage) => dpi.ActiveStages.ToList().IndexOf(stage) + 1;
    }


    private static readonly (string De, string En, X11ButtonAction Action)[] MouseButtonChoices =
    [
        ("Linksklick", "Left click", new(X11ButtonAction.Left)),
        ("Rechtsklick", "Right click", new(X11ButtonAction.Right)),
        ("Mittelklick", "Middle click", new(X11ButtonAction.Middle)),
        ("Vor", "Forward", new(X11ButtonAction.Forward)),
        ("Zurück", "Back", new(X11ButtonAction.Back)),
        ("Doppelklick", "Double click", new(X11ButtonAction.DoubleClick)),
        ("Dauerfeuer", "Rapid fire", new(X11ButtonAction.Fire)),
        ("DPI wechseln", "DPI cycle", new(X11ButtonAction.DpiCycle)),
        ("DPI +", "DPI +", new(X11ButtonAction.DpiUp)),
        ("DPI −", "DPI −", new(X11ButtonAction.DpiDown)),
        ("Hoch scrollen", "Scroll up", new(X11ButtonAction.ScrollUp)),
        ("Runter scrollen", "Scroll down", new(X11ButtonAction.ScrollDown)),
        ("Play/Pause", "Play/pause", new(X11ButtonAction.PlayPause)),
        ("Nächster Titel", "Next track", new(X11ButtonAction.NextTrack)),
        ("Voriger Titel", "Previous track", new(X11ButtonAction.PreviousTrack)),
        ("Lauter", "Volume up", new(X11ButtonAction.VolumeUp)),
        ("Leiser", "Volume down", new(X11ButtonAction.VolumeDown)),
        ("Stumm", "Mute", new(X11ButtonAction.Mute)),
        ("Fenster schließen", "Close window", new(X11ButtonAction.Shortcut, 0x04, 0x3D)),
        ("Kopieren", "Copy", new(X11ButtonAction.Shortcut, 0x01, 0x06)),
        ("Einfügen", "Paste", new(X11ButtonAction.Shortcut, 0x01, 0x19)),
        ("Aus", "Off", new(X11ButtonAction.Disabled))
    ];

    /// <summary>
    /// The choices for one button: the fixed ones, and before "Off" the macro the Attack Shark app stored for this
    /// button. Its id is the button's slot, as the app writes it; the macro's steps stay as the app put them (V-Notch never
    /// sends macro reports, see X11Protocol.Sendable).
    /// </summary>
    internal static IEnumerable<(string De, string En, X11ButtonAction Action)> MouseButtonChoicesFor(int slot)
    {
        foreach (var choice in MouseButtonChoices)
        {
            if (choice.Action.Action == X11ButtonAction.Disabled) yield return ("Makro", "Macro", MacroOf(slot));
            yield return choice;
        }
    }

    internal static X11ButtonAction MacroOf(int slot) => new(X11ButtonAction.Macro, 0, (byte)slot);

    internal static string MouseActionName(X11ButtonAction action)
    {
        foreach (var (de, en, known) in MouseButtonChoices)
            if (known == action) return Say(de, en);
        return action.Action switch
        {
            X11ButtonAction.Macro => Say("Makro", "Macro"),
            X11ButtonAction.Shortcut => Say("Tastenkürzel", "Shortcut"),
            _ => Say($"Andere ({action.Action:X2})", $"Other ({action.Action:X2})")
        };
    }

    private void FillMouseButtons(X11State state)
    {
        if (state.Buttons is not { } buttons) { MouseEmpty(); return; }
        var names = new Dictionary<int, string>
        {
            [1] = Say("Links", "Left"), [2] = Say("Rechts", "Right"), [3] = Say("Mausrad", "Wheel"),
            [7] = Say("Seite vorne", "Side front"), [8] = Say("Seite hinten", "Side rear")
        };
        bool editable = state.CanWrite && state.ButtonsEditable;
        foreach (int slot in X11ButtonSettings.PhysicalSlots)
        {
            var action = buttons[slot];
            var chip = MouseChip(MouseActionName(action), selected: _mouseOpenButton == slot);
            bool canChange = editable && slot != X11ButtonSettings.LeftSlot;
            if (canChange)
            {
                int at = slot;
                chip.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _mouseOpenButton = _mouseOpenButton == at ? 0 : at;
                    _mouseDrawerKey = "";
                    BuildMouse();
                };
            }
            else LockUnless(chip, false);
            chip.ToolTip = slot == X11ButtonSettings.LeftSlot ? Say("Die linke Taste bleibt ein Linksklick.", "The left button stays a left click.") : null;
            MouseRow(names[slot], chip);
            if (_mouseOpenButton != slot || !canChange) continue;
            var choices = new WrapPanel { Margin = new Thickness(MouseLabelWidth, 0, 0, 8) };
            foreach (var (de, en, choice) in MouseButtonChoicesFor(slot))
            {
                var option = MouseChip(Say(de, en), selected: choice == action);
                option.Margin = new Thickness(0, 0, 6, 6);
                int at = slot;
                var pick = choice;
                option.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _mouseOpenButton = 0;
                    if (pick != action) MouseChange(m => m.SetButtonAsync(at, pick));
                    else { _mouseDrawerKey = ""; BuildMouse(); }
                };
                choices.Children.Add(option);
            }
            _mouseRows.Children.Add(choices);
        }
        if (!state.ButtonsEditable)
            _mouseRows.Children.Add(MouseHint(Say("Tasten werden für diese Maus nur angezeigt.", "Buttons are only shown for this mouse.")));
        _mouseRows.Children.Add(MouseHint(Say("„Makro“ spielt das Makro, das die Attack-Shark-App für diese Taste gespeichert hat. Makros anlegen und ändern geht nur in der App.",
            "“Macro” plays the macro the Attack Shark app stored for this button. Macros are made and changed only in the app.")));
    }

    private static readonly (string De, string En, X11LightMode Mode)[] MouseLightModes =
    [
        ("Aus", "Off", X11LightMode.Off), ("Fest", "Static", X11LightMode.Static), ("Atmen", "Breathe", X11LightMode.Breathing),
        ("Neon", "Neon", X11LightMode.Neon), ("Bunt", "Colours", X11LightMode.ColourBreathing), ("DPI", "DPI", X11LightMode.StaticDpi),
        ("DPI-Atmen", "DPI breathe", X11LightMode.BreathingDpi)
    ];

    private static readonly Color[] MouseLightColours =
    [
        Color.FromRgb(0xFF, 0x00, 0x00), Color.FromRgb(0xFF, 0x6A, 0x00), Color.FromRgb(0xFF, 0xD0, 0x00), Color.FromRgb(0x00, 0xFF, 0x40),
        Color.FromRgb(0x00, 0xE5, 0xFF), Color.FromRgb(0x00, 0x40, 0xFF), Color.FromRgb(0x9B, 0x30, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF)
    ];

    private void FillMouseLight(X11State state)
    {
        if (state.Lighting is not { } light) { MouseEmpty(); return; }
        int mode = Array.FindIndex(MouseLightModes, m => m.Mode == light.Mode);
        var modes = Segmented(MouseLightModes.Select(m => Say(m.De, m.En)).ToList(), Math.Max(0, mode),
            index => MouseChange(m => m.SetLightModeAsync(MouseLightModes[index].Mode))).Root;
        LockUnless(modes, state.CanWrite);
        MouseRow(Say("Effekt", "Effect"), modes);

        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        var (r, g, b) = light.Colour;
        foreach (var colour in MouseLightColours)
        {
            bool chosen = colour.R == r && colour.G == g && colour.B == b;
            var swatch = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(colour), BorderBrush = chosen ? CompactInk : Frozen("#33FFFFFF"),
                BorderThickness = new Thickness(chosen ? 2.5 : 1)
            };
            var pick = colour;
            swatch.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                MouseChange(m => m.SetLightColourAsync(pick.R, pick.G, pick.B));
            };
            swatches.Children.Add(swatch);
        }
        LockUnless(swatches, state.CanWrite);
        MouseRow(Say("Farbe", "Colour"), swatches);
        MouseRow(Say("Helligkeit", "Brightness"), MouseSlider(light.Brightness, 1, 8, logarithmic: false, snap: Math.Round,
            format: v => $"{v:0}", commit: v => MouseChange(m => m.SetBrightnessAsync((int)v)), enabled: state.CanWrite));
        var speeds = Segmented(["1", "2", "3", "4", "5"], Math.Clamp(light.Speed - 1, 0, 4), index => MouseChange(m => m.SetLightSpeedAsync(index + 1))).Root;
        LockUnless(speeds, state.CanWrite);
        MouseRow(Say("Tempo", "Speed"), speeds);
        if (state.Dpi is { Indicator: >= 1 and <= 3 } dpi)
        {
            var indicator = Segmented([Say("Blinken", "Blink"), Say("Leuchten", "Glow"), Say("Aus", "Off")], dpi.Indicator - 1,
                index => MouseChange(m => m.SetDpiIndicatorAsync(index + 1))).Root;
            LockUnless(indicator, state.CanWrite);
            MouseRow(Say("DPI-Wechsel zeigen", "Show DPI change"), indicator);
        }
    }

    /// <summary>The eight colours to pick from, the current one ringed.</summary>
    private StackPanel ColourSwatches((byte R, byte G, byte B) current, Action<Color> pick)
    {
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var colour in MouseLightColours)
        {
            bool chosen = colour.R == current.R && colour.G == current.G && colour.B == current.B;
            var swatch = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(colour), BorderBrush = chosen ? CompactInk : Frozen("#33FFFFFF"),
                BorderThickness = new Thickness(chosen ? 2.5 : 1)
            };
            var choice = colour;
            swatch.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                pick(choice);
            };
            swatches.Children.Add(swatch);
        }
        return swatches;
    }

    private void FillMousePower(X11State state)
    {
        if (state.Lighting is not { } light) { MouseEmpty(); return; }
        MouseRow(Say("Schlafen nach", "Sleep after"), MouseSlider(light.SleepMinutes, .5, 30, logarithmic: false,
            snap: v => Math.Round(v * 2) / 2, format: Minutes,
            commit: v => MouseChange(m => m.SetSleepAsync(v)), enabled: state.CanWrite));
        MouseRow(Say("Tiefschlaf nach", "Deep sleep after"), MouseSlider(light.DeepSleepMinutes, 1, 60, logarithmic: false,
            snap: Math.Round, format: Minutes,
            commit: v => MouseChange(m => m.SetDeepSleepAsync((int)v)), enabled: state.CanWrite));
        MouseRow(Say("Tastenreaktion", "Key response"), MouseSlider(light.KeyResponseMs, 4, 50, logarithmic: false,
            snap: v => Math.Round(v / 2) * 2, format: v => $"{v:0} ms",
            commit: v => MouseChange(m => m.SetKeyResponseAsync((int)v)), enabled: state.CanWrite));
        _mouseRows.Children.Add(MouseHint(Say("Kürzere Tastenreaktion klickt schneller, kann aber doppelt auslösen.",
            "A shorter key response clicks faster but may double-click.")));

        static string Minutes(double v) => v < 1 ? "30 s" : v.ToString(v % 1 == 0 ? "0" : "0.0", Loc.GetCulture()) + " min";
    }

    private int _sensGame;
    private readonly Dictionary<string, string> _sensText = new(StringComparer.Ordinal);

    /// <summary>The DPI the calculator works with: the mouse's current stage, or 800 while nothing is read.</summary>
    private static int SensDpi(X11State state) =>
        state.Dpi is { } dpi && dpi.ActiveStages.Contains(dpi.CurrentStage) ? dpi.Dpi(dpi.CurrentStage) : 800;

    /// <summary>
    /// The sensitivity calculator: eDPI and the distance for a full turn at the mouse's current DPI, and the
    /// sensitivity that feels the same in the other games. Only arithmetic: nothing goes to the mouse or a game.
    /// </summary>
    private void FillSensPage(X11State state)
    {
        var game = SensMath.Games[Math.Clamp(_sensGame, 0, SensMath.Games.Count - 1)];
        int dpi = SensDpi(state);
        var culture = Loc.GetCulture();
        var games = Segmented(SensMath.Games.Select(g => g.Name).ToList(), SensMath.Games.ToList().IndexOf(game), index =>
        {
            _sensGame = index;
            _mouseDrawerKey = "";
            BuildMouse();
        }).Root;
        MouseRow(Say("Spiel", "Game"), games);

        var box = new TextBox
        {
            Text = _sensText.GetValueOrDefault(game.Name) ?? game.TypicalSens.ToString(culture), Width = 110, FontSize = 14,
            Background = Frozen("#171719"), Foreground = CompactInk, CaretBrush = CompactInk, BorderBrush = Frozen("#48484C"),
            Padding = new Thickness(8, 3, 8, 3), MaxLength = 8
        };
        System.Windows.Automation.AutomationProperties.SetName(box, Say("Ingame-Sensitivität", "In-game sensitivity"));
        box.PreviewMouseLeftButtonDown += (_, _) =>
        {
            KeyboardInputRequested?.Invoke(true);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (box.IsVisible) Keyboard.Focus(box); });
        };
        box.LostKeyboardFocus += (_, _) => KeyboardInputRequested?.Invoke(false);
        MouseRow(Say("Ingame-Sens", "In-game sens"), box);
        MouseRow("DPI", SchoolText(state.Dpi != null
            ? Say($"{dpi.ToString("N0", culture)} (aktuelle Stufe der Maus)", $"{dpi.ToString("N0", culture)} (the mouse's current stage)")
            : dpi.ToString("N0", culture), 13, CompactInk));
        var edpi = SchoolText("", 13, CompactInk, FontWeights.SemiBold);
        MouseRow("eDPI", edpi);
        var turn = SchoolText("", 13, CompactInk, FontWeights.SemiBold);
        MouseRow(Say("360°-Drehung", "360° turn"), turn);
        var others = SchoolText("", 12.5, LinkInk);
        others.TextWrapping = TextWrapping.Wrap;
        MouseRow(Say("Gleich in", "Same feel in"), others);

        void Show()
        {
            if (!SensMath.TryParse(box.Text, out double sens))
            {
                edpi.Text = turn.Text = "–";
                others.Text = "";
                return;
            }
            _sensText[game.Name] = box.Text;
            edpi.Text = SensMath.Edpi(dpi, sens).ToString("N0", culture);
            turn.Text = SensMath.CmPer360(dpi, sens, game.Yaw).ToString("0.0", culture) + " cm";
            others.Text = string.Join("  ·  ", SensMath.Games.Where(g => g != game).Select(g => $"{g.Name} {SensMath.Convert(sens, game, g).ToString("0.###", culture)}"));
        }
        box.TextChanged += (_, _) => Show();
        Show();
    }

    private void FillPointerPage()
    {
        if (_pointer == null) return;
        var values = _pointer.Read();
        MouseRow(Say("Zeigertempo", "Pointer speed"), MouseSlider(values.Speed, WindowsPointerSettings.MinSpeed, WindowsPointerSettings.MaxSpeed,
            logarithmic: false, snap: Math.Round, format: v => $"{v:0}",
            commit: v => PointerChange(p => p.SetSpeed((int)v)), enabled: true));
        MouseSwitchRow(Say("Zeigerbeschleunigung", "Pointer precision"), Say("„Zeigerbeschleunigung verbessern“ von Windows", "Windows' \"Enhance pointer precision\""),
            values.Acceleration, true, on => PointerChange(p => p.SetAcceleration(on)));
        MouseRow(Say("Scrollzeilen", "Scroll lines"), MouseSlider(values.ScrollLines, WindowsPointerSettings.MinScrollLines, WindowsPointerSettings.MaxScrollLines,
            logarithmic: false, snap: Math.Round, format: v => $"{v:0}",
            commit: v => PointerChange(p => p.SetScrollLines((int)v)), enabled: true));
        MouseRow(Say("Doppelklick", "Double click"), MouseSlider(values.DoubleClickMs, WindowsPointerSettings.MinDoubleClickMs, WindowsPointerSettings.MaxDoubleClickMs,
            logarithmic: false, snap: v => Math.Round(v / 10) * 10, format: v => $"{v:0} ms",
            commit: v => PointerChange(p => p.SetDoubleClickMs((int)v)), enabled: true));
        MouseSwitchRow(Say("Tasten tauschen", "Swap buttons"), Say("Rechte Taste als Hauptklick", "Right button as the main click"),
            values.SwapButtons, true, on => PointerChange(p => p.SetSwapButtons(on)));
    }

    /// <summary>
    /// The keyboard face: which keyboards are there, Windows' key repeat, the Windows shortcuts a held key can set off
    /// in a game, and the laptop keyboard's light where the OMEN helper reports one. Nothing goes to an external
    /// keyboard: its light and keys need a protocol V-Notch does not know (its maker's program sets them).
    /// </summary>
    private void FillKeyboardPage()
    {
        if (_pointer == null) return;
        var values = _pointer.Read();
        if (_laptopKeyboardRead == 0) ReadLaptopKeyboard();
        _keyboardNameList ??= _keyboardNames();
        var connected = _keyboardNameList.ToList();
        if (_laptopKeyboard != null) connected.Add(Say("Laptop-Tastatur", "Laptop keyboard"));
        var heading = SchoolText(connected.Count > 0 ? string.Join("  ·  ", connected) : Say("Keine Tastatur erkannt", "No keyboard found"), 12);
        heading.Margin = new Thickness(0, 0, 0, 10);
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        _mouseRows.Children.Add(heading);

        var delay = Segmented(["250 ms", "500 ms", "750 ms", "1 s"], Math.Clamp(values.KeyDelay, 0, WindowsPointerSettings.MaxKeyDelay),
            index => PointerChange(p => p.SetKeyDelay(index))).Root;
        MouseRow(Say("Verzögerung", "Repeat delay"), delay);
        MouseRow(Say("Wiederholrate", "Repeat rate"), MouseSlider(values.KeyRate, 0, WindowsPointerSettings.MaxKeyRate, logarithmic: false,
            snap: Math.Round, format: v => $"{2.5 + v * 27.5 / WindowsPointerSettings.MaxKeyRate:0} /s",
            commit: v => PointerChange(p => p.SetKeyRate((int)v)), enabled: true));
        _mouseRows.Children.Add(MouseHint(Say("Eine gedrückte Taste wartet so lange, bis sie sich wiederholt (aaaa…), und wiederholt sich dann so oft pro Sekunde.",
            "A held key waits this long before it repeats (aaaa…), then repeats this often per second.")));

        var shortcuts = SchoolText(Say("Windows-Kurzbefehle, die im Spiel stören", "Windows shortcuts that get in the way in games"), 13, CompactInk, FontWeights.SemiBold);
        shortcuts.Margin = new Thickness(0, 10, 0, 6);
        _mouseRows.Children.Add(shortcuts);
        MouseSwitchRow(Say("5× Umschalt", "5× Shift"), Say("öffnet die Einrastfunktion", "opens Sticky Keys"), values.StickyKeysShortcut, true,
            on => PointerChange(p => p.SetShortcut(AccessShortcut.StickyKeys, on)));
        MouseSwitchRow(Say("Umschalt 8 s", "Shift held 8 s"), Say("öffnet die Anschlagverzögerung", "opens Filter Keys"), values.FilterKeysShortcut, true,
            on => PointerChange(p => p.SetShortcut(AccessShortcut.FilterKeys, on)));
        MouseSwitchRow(Say("Num 5 s", "Num Lock 5 s"), Say("schaltet die Statustöne ein", "turns on Toggle Keys tones"), values.ToggleKeysShortcut, true,
            on => PointerChange(p => p.SetShortcut(AccessShortcut.ToggleKeys, on)));

        if (_laptopKeyboard is { KeyboardLight: { } on } laptop)
        {
            MouseSwitchRow(Say("Laptop-Tastatur", "Laptop keyboard"), Say("Beleuchtung", "Backlight"), on, true,
                value => LaptopKeyboardChange(() => _laptopLight(value)));
            if (on)
            {
                var current = ParseHexColour(laptop.KeyboardColor);
                MouseRow(Say("Farbe", "Colour"), ColourSwatches(current, colour =>
                    LaptopKeyboardChange(() => _laptopColour($"#{colour.R:X2}{colour.G:X2}{colour.B:X2}"))));
            }
        }
        else if (_laptopKeyboard != null)
            _mouseRows.Children.Add(MouseHint(Say("Das Licht der Laptop-Tastatur lässt sich hier nicht stellen: das BIOS meldet keins (nur die Fn-Taste).",
                "The laptop keyboard's light cannot be set here: the BIOS reports none (only the Fn key).")));
        _mouseRows.Children.Add(MouseHint(Say("Licht und Tasten einer externen Tastatur stellt deren eigenes Programm ein; V-Notch sendet nichts an Tastaturen, deren Protokoll es nicht kennt.",
            "An external keyboard's light and keys are set in its own program; V-Notch sends nothing to keyboards whose protocol it does not know.")));
    }

    private async void ReadLaptopKeyboard()
    {
        _laptopKeyboardRead = 1;
        try
        {
            _laptopKeyboard = await Task.Run(_laptopRead);
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("MOUSE", ex, "Laptop keyboard read failed");
        }
        _laptopKeyboardRead = 2;
        _mouseDrawerKey = "";
        BuildMouse();
    }

    private async void LaptopKeyboardChange(Func<bool> change)
    {
        try
        {
            if (!await Task.Run(change)) RuntimeLog.Warn("MOUSE", "The OMEN helper did not take the keyboard light change.");
            _laptopKeyboard = await Task.Run(_laptopRead);
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("MOUSE", ex, "Laptop keyboard change failed");
        }
        _mouseDrawerKey = "";
        BuildMouse();
    }

    private static (byte R, byte G, byte B) ParseHexColour(string? hex) =>
        hex is { Length: 7 } && hex[0] == '#' && int.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out int rgb)
            ? ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            : ((byte)0, (byte)0, (byte)0);

    #endregion

    #region Changes

    private async void MouseChange(Func<X11Mouse, Task<bool>> change)
    {
        if (_mouse == null) return;
        try
        {
            if (!await change(_mouse))
            {
                // Not taken: show what the mouse really has again.
                _mouseDrawerKey = _mouseStagesKey = "";
                BuildMouse();
            }
        }
        catch (Exception ex)
        {
            RuntimeLog.Error("MOUSE", ex, "Mouse change failed");
        }
    }

    private void PointerChange(Action<IPointerSettings> change)
    {
        if (_pointer == null) return;
        try
        {
            change(_pointer);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            RuntimeLog.Warn("MOUSE", $"Windows mouse setting failed: {ex.Message}");
        }
        _mouseDrawerKey = "";
        BuildMouse();
    }

    #endregion

    #region Pieces

    private void MouseEmpty()
    {
        var state = _mouse?.State;
        _mouseRows.Children.Add(MouseHint(state is not { Found: true } ? Say("Keine Maus verbunden.", "No mouse connected.")
            : state.Answering || state.Loading ? Say("Wird gelesen, sobald die Hand von der Maus ist …", "Read as soon as the hand is off the mouse …")
            : Say("Die Maus schläft – kurz bewegen, dann wird gelesen.", "The mouse is asleep – move it briefly and it is read.")));
    }

    private TextBlock MouseHint(string text)
    {
        var hint = SchoolText(text, 12);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 4, 0, 4);
        return hint;
    }

    private void MouseRow(string label, FrameworkElement control) => MouseRow(SchoolText(label, 13, CompactInk), control);

    private void MouseRow(FrameworkElement label, FrameworkElement control)
    {
        label.Width = MouseLabelWidth;
        label.VerticalAlignment = VerticalAlignment.Center;
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Left;
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8), MinHeight = 28, LastChildFill = true };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);
        row.Children.Add(control);
        _mouseRows.Children.Add(row);
    }

    private void MouseSwitchRow(string label, string note, bool on, bool enabled, Action<bool> changed)
    {
        var toggle = TintedToggle(on, MouseViolet, changed);
        var hint = SchoolText(note, 12);
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(10, 0, 0, 0);
        var item = new StackPanel { Orientation = Orientation.Horizontal, Children = { toggle, hint } };
        LockUnless(item, enabled);
        MouseRow(label, item);
    }

    private Border MouseChip(string text, bool selected)
    {
        var label = SchoolText(text, 12.5, selected ? CompactInk : LinkInk);
        label.VerticalAlignment = VerticalAlignment.Center;
        return new Border
        {
            Height = 26, CornerRadius = new CornerRadius(13), Padding = new Thickness(11, 0, 11, 0), Cursor = Cursors.Hand,
            Background = selected ? Frozen("#2E9C8CF2") : Frozen("#12FFFFFF"), BorderBrush = selected ? MouseInk : Frozen("#1BFFFFFF"),
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Child = label
        };
    }

    private static void LockUnless(FrameworkElement element, bool enabled)
    {
        if (enabled) return;
        element.IsEnabled = false;
        element.Opacity = .45;
    }

    /// <summary>
    /// A level to drag: it follows the pointer at once but goes to the mouse (or Windows) only when let go, and only
    /// when it changed, so a drag is one change and not dozens. The wheel does not touch it (scrolling the drawer over
    /// a slider must never change a sensitivity), and a drag the window takes away goes back to where it started.
    /// </summary>
    private FrameworkElement MouseSlider(double value, double min, double max, bool logarithmic, Func<double, double> snap,
        Func<double, string> format, Action<double> commit, bool enabled)
    {
        double current = Math.Clamp(value, min, max), start = current;
        bool dragging = false;
        var fill = new Border { Background = MouseFillBrush, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        var text = SchoolText("", 12.5, CompactInk, FontWeights.SemiBold);
        text.HorizontalAlignment = HorizontalAlignment.Right;
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(0, 0, 10, 0);
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        var track = new Grid
        {
            Width = MouseSliderWidth, Height = MouseSliderHeight, Background = Frozen("#12FFFFFF"), Cursor = Cursors.Hand,
            Clip = new RectangleGeometry(new Rect(0, 0, MouseSliderWidth, MouseSliderHeight), 7, 7),
            Children = { fill, text, new Border { BorderBrush = Frozen("#33FFFFFF"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), IsHitTestVisible = false } }
        };

        double ToPosition(double v) => logarithmic ? Math.Log(v / min) / Math.Log(max / min) : (v - min) / (max - min);
        double FromPosition(double p) => logarithmic ? min * Math.Pow(max / min, p) : min + p * (max - min);
        void Show(double v)
        {
            current = Math.Clamp(snap(Math.Clamp(v, min, max)), min, max);
            fill.Width = Math.Clamp(ToPosition(current), 0, 1) * MouseSliderWidth;
            text.Text = format(current);
        }
        void Follow(MouseEventArgs e) => Show(FromPosition(Math.Clamp(e.GetPosition(track).X / MouseSliderWidth, 0, 1)));

        Show(current);
        if (!enabled)
        {
            LockUnless(track, false);
            return track;
        }
        void End(bool keep)
        {
            if (!dragging) return;
            dragging = false;
            _mouseSliding = Math.Max(0, _mouseSliding - 1);
            if (!keep) Show(start);
            else if (current != start) commit(current);
        }
        track.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            dragging = true;
            start = current;
            _mouseSliding++;
            track.CaptureMouse();
            Follow(e);
        };
        track.MouseMove += (_, e) => { if (dragging) Follow(e); };
        track.MouseLeftButtonUp += (_, e) =>
        {
            if (!dragging) return;
            e.Handled = true;
            End(keep: true);
            track.ReleaseMouseCapture();
        };
        // Capture taken away without letting go (the notch closed, another window): nothing is sent.
        track.LostMouseCapture += (_, _) => End(keep: false);
        return track;
    }

    #endregion
}
