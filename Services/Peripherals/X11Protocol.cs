using System.Buffers.Binary;
using System.Collections.Frozen;

namespace VNotch.Services.Peripherals;

/// <summary>
/// The configuration protocol of the Attack Shark X11 (and mice on the same firmware): HID feature reports on the
/// receiver's interface 2, usage page 0x0B, each write answered by an acknowledgment on usage page 0x0A. The byte
/// layouts follow the protocol notes of the MIT-licensed attack-shark-x11-driver by HarukaYamamoto0
/// (github.com/HarukaYamamoto0/attack-shark-x11-driver). Everything here is pure bytes in, bytes out; X11Mouse talks.
/// </summary>
internal static class X11Protocol
{
    public const ushort VendorId = 0x1D57;
    public const ushort WirelessProductId = 0xFA60;
    public const ushort WiredProductId = 0xFA55;
    public const ushort CommandUsagePage = 0x0B;
    public const ushort EventsUsagePage = 0x0A;

    public const byte DpiReport = 0x04;
    public const byte LightingReport = 0x05;
    public const byte PollingReport = 0x06;
    public const byte ButtonsReport = 0x08;
    public const byte ProfileReport = 0x0C;
    public const byte ReadGrantReport = 0xA0;
    public const byte EventReport = 0x03;

    /// <summary>
    /// The only reports V-Notch ever sends. Report 0x10 makes the firmware store a bootloader flag and restart into
    /// its USB bootloader, so nothing outside this list goes out, whatever a caller asks for. Macro steps (report 0x09)
    /// are not on it either: on this firmware they went unconfirmed and left the mouse hanging until the receiver was
    /// plugged in again. A button plays its stored macro through report 0x08 alone, as the Attack Shark app does it.
    /// </summary>
    public static readonly FrozenSet<byte> Sendable =
        new byte[] { DpiReport, LightingReport, PollingReport, ButtonsReport, ReadGrantReport }.ToFrozenSet();

    /// <summary>The reports V-Notch reads, each after its own read grant.</summary>
    public static readonly FrozenSet<byte> Readable =
        new byte[] { DpiReport, LightingReport, PollingReport, ButtonsReport, ProfileReport }.ToFrozenSet();

    public static int ReportLength(byte report) => report switch
    {
        DpiReport => 0x38,
        LightingReport => 0x0F,
        PollingReport => 0x09,
        ButtonsReport => 0x3B,
        ProfileReport => 0x0A,
        ReadGrantReport => 0x08,
        _ => throw new ArgumentOutOfRangeException(nameof(report), report, "Not a report V-Notch reads or writes.")
    };

    /// <summary>Asks for one read: the next GET_REPORT returns <paramref name="report"/> (the grant is used up by it).</summary>
    public static byte[] ReadGrantRequest(byte report, byte parameter) =>
        [ReadGrantReport, report, (byte)ReportLength(report), 0x00, parameter, 0x00, 0x00, 0x00];

    public static bool IsGranted(ReadOnlySpan<byte> answer) => answer.Length > 1 && answer[0] == ReadGrantReport && answer[1] == 0x01;

    /// <summary>The active profile from report 0x0C: the profile and the profile count, each followed by its complement.</summary>
    public static int ParseProfile(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6 || data[0] != ProfileReport) return 1;
        bool valid = data[3] == (byte)~data[2] && data[5] == (byte)~data[4] && data[2] is >= 1 and <= 5;
        return valid ? data[2] : 1;
    }

    public static X11Event ParseEvent(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != EventReport) return default;
        return data[2] switch
        {
            0x40 or 0x41 => new X11Event(X11EventKind.Battery, data[3], data[4]),
            0x50 => new X11Event(X11EventKind.Acknowledgment, data[3], data[4]),
            0x10 => new X11Event(X11EventKind.DpiStage, data[3], data[4]),
            _ => new X11Event(X11EventKind.Other, data[3], data[4])
        };
    }

    internal static int Sum(ReadOnlySpan<byte> bytes)
    {
        int sum = 0;
        foreach (byte b in bytes) sum += b;
        return sum;
    }

    #region DPI encoding

    public const int MinDpi = 50;
    public const int MaxDpi = 18000;

    // The PAW3311's steps: index n is 50 + 50·n DPI up to 10 000, then 10 100 + 100·(n − 200) up to 12 000 (only read:
    // V-Notch writes everything above 10 000 as half of it with the stage's "double" flag, the way the official app
    // stores 18 000).
    private static readonly byte[] Dpi3311 =
    [
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0E, 0x0F, 0x10, 0x11, 0x12,
        0x13, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20, 0x22, 0x23, 0x24, 0x25,
        0x26, 0x27, 0x29, 0x2A, 0x2B, 0x2C, 0x2D, 0x2F, 0x30, 0x31, 0x32, 0x33, 0x34, 0x36, 0x37, 0x38,
        0x39, 0x3A, 0x3B, 0x3D, 0x3E, 0x3F, 0x40, 0x41, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x4A, 0x4B,
        0x4C, 0x4D, 0x4E, 0x4F, 0x51, 0x52, 0x53, 0x54, 0x55, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5E,
        0x5F, 0x60, 0x61, 0x62, 0x63, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6B, 0x6C, 0x6D, 0x6E, 0x6F, 0x70,
        0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7F, 0x80, 0x81, 0x82, 0x83,
        0x84, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8D, 0x8E, 0x8F, 0x90, 0x91, 0x93, 0x94, 0x95, 0x96,
        0x97, 0x98, 0x9A, 0x9B, 0x9C, 0x9D, 0x9E, 0x9F, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0xA7, 0xA8, 0xA9,
        0xAA, 0xAB, 0xAC, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBB, 0xBC,
        0xBD, 0xBE, 0xBF, 0xC0, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC9, 0xCA, 0xCB, 0xCC, 0xCD, 0xCF,
        0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB, 0xDD, 0xDE, 0xDF, 0xE0, 0xE1,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xEA, 0xEB, 0x76, 0x77, 0x79, 0x7A, 0x7B, 0x7C, 0x7D, 0x7F,
        0x80, 0x81, 0x82, 0x83, 0x84, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x8B, 0x8D
    ];

    /// <summary>The nearest value the sensor can take: steps of 50 up to 10 000, of 100 above.</summary>
    public static int SnapDpi(int dpi)
    {
        dpi = Math.Clamp(dpi, MinDpi, MaxDpi);
        return dpi <= 10000 ? Math.Clamp(RoundTo(dpi, 50), MinDpi, 10000) : Math.Max(10100, RoundTo(dpi, 100));
    }

    public static (byte Low, byte High, bool Double) EncodeDpi(int dpi)
    {
        dpi = SnapDpi(dpi);
        bool doubled = dpi > 10000;
        int value = doubled ? dpi / 2 : dpi;
        return (Dpi3311[(value - 50) / 50], 0, doubled);
    }

    public static int DecodeDpi(byte low, byte high, bool doubled)
    {
        if (low == 0 && high == 0) return 0;
        int value;
        if (high == 0)
        {
            int index = Array.IndexOf(Dpi3311, low, 0, 200);
            value = index >= 0 ? 50 + index * 50 : MinDpi;
        }
        else
        {
            int index = Array.IndexOf(Dpi3311, low, 200);
            value = index >= 0 ? 10100 + (index - 200) * 100 : 10100;
        }
        return doubled ? value * 2 : value;
    }

    private static int RoundTo(int value, int step) => (int)Math.Round(value / (double)step, MidpointRounding.AwayFromZero) * step;

    #endregion
}

internal enum X11EventKind { None, Battery, Acknowledgment, DpiStage, Other }

/// <summary>One message from the events collection: <c>03 &lt;device&gt; &lt;code&gt; A B</c>.</summary>
internal readonly record struct X11Event(X11EventKind Kind, byte A, byte B);

/// <summary>Report 0x04: up to eight DPI stages with their colours, the active one, Angle Snap and Ripple Control.</summary>
internal sealed class X11DpiSettings
{
    public const int Stages = 8;
    private readonly byte[] _raw;

    private X11DpiSettings(byte[] raw) => _raw = raw;

    public static X11DpiSettings? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < X11Protocol.ReportLength(X11Protocol.DpiReport) || data[0] != X11Protocol.DpiReport) return null;
        var raw = data[..X11Protocol.ReportLength(X11Protocol.DpiReport)].ToArray();
        return X11Protocol.Sum(raw.AsSpan(3, 47)) == BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(50)) ? new X11DpiSettings(raw) : null;
    }

    public int ProfileId => _raw[2];
    public bool AngleSnap => (_raw[3] & 0x0F) == 1;
    public bool RippleControl => (_raw[4] & 0x0F) == 1;
    public int CurrentStage => _raw[24];

    /// <summary>The stages the DPI button cycles through (1-based), in order.</summary>
    public IReadOnlyList<int> ActiveStages => Enumerable.Range(1, Stages).Where(s => (_raw[5] & (1 << (s - 1))) != 0).ToList();

    public int Dpi(int stage)
    {
        int i = CheckStage(stage);
        return X11Protocol.DecodeDpi(_raw[8 + i], _raw[16 + i], (_raw[6] & (1 << i)) != 0);
    }

    public (byte R, byte G, byte B) Colour(int stage)
    {
        int at = 25 + CheckStage(stage) * 3;
        return (_raw[at], _raw[at + 1], _raw[at + 2]);
    }

    public X11DpiSettings WithDpi(int stage, int dpi)
    {
        int i = CheckStage(stage);
        var (low, high, doubled) = X11Protocol.EncodeDpi(dpi);
        var raw = (byte[])_raw.Clone();
        raw[8 + i] = low;
        raw[16 + i] = high;
        // The official app sets a doubled stage's flag in both bytes (18 000 reads back as 20 20), so both follow it.
        raw[6] = (byte)(doubled ? raw[6] | (1 << i) : raw[6] & ~(1 << i));
        raw[7] = (byte)(doubled ? raw[7] | (1 << i) : raw[7] & ~(1 << i));
        return new X11DpiSettings(raw);
    }

    public X11DpiSettings WithCurrentStage(int stage)
    {
        CheckStage(stage);
        if (!ActiveStages.Contains(stage)) throw new ArgumentOutOfRangeException(nameof(stage), stage, "Not an active stage.");
        var raw = (byte[])_raw.Clone();
        raw[24] = (byte)stage;
        return new X11DpiSettings(raw);
    }

    /// <summary>How the mouse shows a DPI change: 1 blinks the stage's colour, 2 shows it a moment, 3 nothing.</summary>
    public int Indicator => _raw[49];

    public X11DpiSettings WithIndicator(int indicator)
    {
        if (indicator is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(indicator), indicator, "1 to 3.");
        var raw = (byte[])_raw.Clone();
        raw[49] = (byte)indicator;
        return new X11DpiSettings(raw);
    }

    public X11DpiSettings WithColour(int stage, byte r, byte g, byte b)
    {
        int at = 25 + CheckStage(stage) * 3;
        var raw = (byte[])_raw.Clone();
        raw[at] = r;
        raw[at + 1] = g;
        raw[at + 2] = b;
        return new X11DpiSettings(raw);
    }

    public X11DpiSettings WithAngleSnap(bool on) => WithNibble(3, on);

    public X11DpiSettings WithRippleControl(bool on) => WithNibble(4, on);

    public byte[] ToReport()
    {
        var raw = (byte[])_raw.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(50), (ushort)X11Protocol.Sum(raw.AsSpan(3, 47)));
        return raw;
    }

    private X11DpiSettings WithNibble(int at, bool on)
    {
        var raw = (byte[])_raw.Clone();
        raw[at] = (byte)((raw[at] & 0xF0) | (on ? 1 : 0));
        return new X11DpiSettings(raw);
    }

    private static int CheckStage(int stage) =>
        stage is >= 1 and <= Stages ? stage - 1 : throw new ArgumentOutOfRangeException(nameof(stage), stage, "Stages are 1 to 8.");
}

internal enum X11LightMode { Off = 0, Static = 1, Breathing = 2, Neon = 3, ColourBreathing = 4, StaticDpi = 5, BreathingDpi = 6 }

/// <summary>Report 0x05: the light, its speed and brightness, both sleep timers and the key response time.</summary>
internal sealed class X11LightingSettings
{
    private readonly byte[] _raw;

    private X11LightingSettings(byte[] raw) => _raw = raw;

    public static X11LightingSettings? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < X11Protocol.ReportLength(X11Protocol.LightingReport) || data[0] != X11Protocol.LightingReport) return null;
        var raw = data[..X11Protocol.ReportLength(X11Protocol.LightingReport)].ToArray();
        return X11Protocol.Sum(raw.AsSpan(3, 8)) == BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(11)) ? new X11LightingSettings(raw) : null;
    }

    public int ProfileId => _raw[2];
    public X11LightMode Mode => (X11LightMode)(_raw[3] >> 4);
    /// <summary>1 (very slow) to 5 (very fast).</summary>
    public int Speed => _raw[4] & 0x0F;
    /// <summary>1 to 8.</summary>
    public int Brightness => _raw[5] & 0x0F;
    public (byte R, byte G, byte B) Colour => (_raw[6], _raw[7], _raw[8]);
    /// <summary>Light sleep after this many minutes without use, 0.5 to 30 in half minutes.</summary>
    public double SleepMinutes => _raw[9] / 2.0;
    /// <summary>Deep sleep after 1 to 60 minutes.</summary>
    public int DeepSleepMinutes => (_raw[4] & 0xF0) | (_raw[5] >> 4);
    /// <summary>Debounce of the buttons, 4 to 50 ms in steps of 2.</summary>
    public int KeyResponseMs => _raw[10] * 2;

    public X11LightingSettings WithMode(X11LightMode mode) => With(raw => raw[3] = (byte)((int)mode << 4));

    public X11LightingSettings WithSpeed(int speed) =>
        With(raw => raw[4] = (byte)((raw[4] & 0xF0) | Math.Clamp(speed, 1, 5)));

    public X11LightingSettings WithBrightness(int brightness) =>
        With(raw => raw[5] = (byte)((raw[5] & 0xF0) | Math.Clamp(brightness, 1, 8)));

    public X11LightingSettings WithColour(byte r, byte g, byte b) => With(raw => { raw[6] = r; raw[7] = g; raw[8] = b; });

    public X11LightingSettings WithSleepMinutes(double minutes) =>
        With(raw => raw[9] = (byte)Math.Clamp((int)Math.Round(minutes * 2, MidpointRounding.AwayFromZero), 1, 60));

    public X11LightingSettings WithDeepSleepMinutes(int minutes)
    {
        minutes = Math.Clamp(minutes, 1, 60);
        return With(raw =>
        {
            raw[4] = (byte)((minutes & 0xF0) | (raw[4] & 0x0F));
            raw[5] = (byte)(((minutes & 0x0F) << 4) | (raw[5] & 0x0F));
        });
    }

    public X11LightingSettings WithKeyResponseMs(int ms) =>
        With(raw => raw[10] = (byte)(Math.Clamp(ms - ms % 2, 4, 50) / 2));

    public byte[] ToReport()
    {
        var raw = (byte[])_raw.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(11), (ushort)X11Protocol.Sum(raw.AsSpan(3, 8)));
        return raw;
    }

    private X11LightingSettings With(Action<byte[]> change)
    {
        var raw = (byte[])_raw.Clone();
        change(raw);
        return new X11LightingSettings(raw);
    }
}

/// <summary>Report 0x06: the polling rate, 125 to 1000 Hz, checked by its complement.</summary>
internal sealed class X11PollingSettings
{
    public static readonly IReadOnlyList<int> Rates = [125, 250, 500, 1000];
    private readonly byte[] _raw;

    private X11PollingSettings(byte[] raw) => _raw = raw;

    public static X11PollingSettings? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < X11Protocol.ReportLength(X11Protocol.PollingReport) || data[0] != X11Protocol.PollingReport) return null;
        var raw = data[..X11Protocol.ReportLength(X11Protocol.PollingReport)].ToArray();
        return raw[4] == (byte)(raw[3] ^ 0xFF) && Hz(raw[3]) > 0 ? new X11PollingSettings(raw) : null;
    }

    public int Rate => Hz(_raw[3]);

    public X11PollingSettings WithRate(int hz)
    {
        byte code = hz switch
        {
            125 => 0x08,
            250 => 0x04,
            500 => 0x02,
            1000 => 0x01,
            _ => throw new ArgumentOutOfRangeException(nameof(hz), hz, "125, 250, 500 or 1000 Hz.")
        };
        var raw = (byte[])_raw.Clone();
        raw[3] = code;
        return new X11PollingSettings(raw);
    }

    public byte[] ToReport()
    {
        var raw = (byte[])_raw.Clone();
        raw[4] = (byte)(raw[3] ^ 0xFF);
        return raw;
    }

    private static int Hz(byte code) => code switch { 0x08 => 125, 0x04 => 250, 0x02 => 500, 0x01 => 1000, _ => 0 };
}

/// <summary>What a button does: the firmware action, then modifiers and a key for keyboard shortcuts.</summary>
internal readonly record struct X11ButtonAction(byte Action, byte Modifiers = 0, byte Key = 0)
{
    public const byte Disabled = 0x01, Left = 0x02, Right = 0x03, Middle = 0x04, Back = 0x05, Forward = 0x06,
        DoubleClick = 0x07, Fire = 0x08, ScrollUp = 0x09, ScrollDown = 0x0A, DpiCycle = 0x0D, DpiUp = 0x0E, DpiDown = 0x0F,
        Shortcut = 0x11, Macro = 0x12, PreviousTrack = 0x16, NextTrack = 0x17, PlayPause = 0x18, Mute = 0x1A,
        VolumeUp = 0x1B, VolumeDown = 0x1C, ModeKey = 0x3C;
}

/// <summary>
/// Report 0x08: 18 three-byte slots. Some firmware hands slots back in other places than it takes them (written 7 reads
/// back as 5, 8 as 6, 6 as 8, 17 and 18 swap, and read slot 7 holds the protected mode key 0x3C); other firmware (a
/// receiver with version 0x1105, for one) returns them in the order it takes them. A read is put into the written order for
/// either, and every change is read back and compared before more are allowed (X11Mouse).
/// </summary>
internal sealed class X11ButtonSettings
{
    public const int Slots = 18;
    // Written slot (index 1..18) ← the slot it reads back from on reordering firmware; 0: not readable.
    private static readonly int[] ReorderedReadSlotFor = [0, 1, 2, 3, 4, 0, 8, 5, 6, 9, 10, 11, 12, 13, 14, 15, 16, 18, 17];

    /// <summary>The X11's buttons by the slot they are written to: left, right, wheel, front and rear side button.</summary>
    public static readonly IReadOnlyList<int> PhysicalSlots = [1, 2, 3, 7, 8];
    public const int LeftSlot = 1;

    private readonly byte[] _raw;

    private X11ButtonSettings(byte[] raw) => _raw = raw;

    /// <summary>Turns a read (in the firmware's read order, checksum checked) into the written order.</summary>
    public static X11ButtonSettings? ParseRead(ReadOnlySpan<byte> data)
    {
        int length = X11Protocol.ReportLength(X11Protocol.ButtonsReport);
        if (data.Length < length || data[0] != X11Protocol.ButtonsReport) return null;
        if (X11Protocol.Sum(data.Slice(3, 54)) != BinaryPrimitives.ReadUInt16BigEndian(data[57..])) return null;
        bool reordered = IsReordered(data);
        var raw = new byte[length];
        raw[0] = X11Protocol.ButtonsReport;
        raw[1] = (byte)length;
        raw[2] = data[2];
        for (int slot = 1; slot <= Slots; slot++)
        {
            int from = reordered ? ReorderedReadSlotFor[slot] : slot;
            int to = 3 + (slot - 1) * 3;
            if (from == 0) { raw[to] = X11ButtonAction.Disabled; continue; }
            data.Slice(3 + (from - 1) * 3, 3).CopyTo(raw.AsSpan(to));
        }
        return new X11ButtonSettings(raw);
    }

    public int ProfileId => _raw[2];

    public X11ButtonAction this[int slot]
    {
        get
        {
            int at = Offset(slot);
            return new X11ButtonAction(_raw[at], _raw[at + 1], _raw[at + 2]);
        }
    }

    /// <summary>A new mapping for one button. The left button stays a left click, so the mouse can always click.</summary>
    public X11ButtonSettings With(int slot, X11ButtonAction action)
    {
        if (slot == LeftSlot) throw new ArgumentOutOfRangeException(nameof(slot), slot, "The left button keeps its click.");
        if (action.Action is X11ButtonAction.ModeKey or 0) throw new ArgumentOutOfRangeException(nameof(action), action, "Not a button action.");
        int at = Offset(slot);
        var raw = (byte[])_raw.Clone();
        raw[at] = action.Action;
        raw[at + 1] = action.Modifiers;
        raw[at + 2] = action.Key;
        return new X11ButtonSettings(raw);
    }

    /// <summary>Reordering firmware shows its protected mode key in read slot 7; the other kind keeps a button there.</summary>
    public static bool IsReordered(ReadOnlySpan<byte> read) =>
        read.Length > 23 && read[0] == X11Protocol.ButtonsReport && read[3 + 6 * 3] == X11ButtonAction.ModeKey;

    /// <summary>True when a read of the firmware matches this mapping on every physical button.</summary>
    public bool MatchesOnButtons(X11ButtonSettings read) => PhysicalSlots.All(slot => this[slot] == read[slot]);

    public byte[] ToReport()
    {
        var raw = (byte[])_raw.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(57), (ushort)X11Protocol.Sum(raw.AsSpan(3, 54)));
        return raw;
    }

    private static int Offset(int slot) =>
        slot is >= 1 and <= Slots ? 3 + (slot - 1) * 3 : throw new ArgumentOutOfRangeException(nameof(slot), slot, "Slots are 1 to 18.");
}
