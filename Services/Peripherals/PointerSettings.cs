using System.Runtime.InteropServices;

namespace VNotch.Services.Peripherals;

/// <summary>Windows' own mouse settings, as Settings › Bluetooth &amp; devices › Mouse holds them.</summary>
internal sealed record PointerValues(int Speed, bool Acceleration, int ScrollLines, int DoubleClickMs, bool SwapButtons);

internal interface IPointerSettings
{
    PointerValues Read();
    void SetSpeed(int speed);
    void SetAcceleration(bool on);
    void SetScrollLines(int lines);
    void SetDoubleClickMs(int ms);
    void SetSwapButtons(bool swap);
}

/// <summary>
/// Reads and writes them through SystemParametersInfo, saved to the profile and announced to other apps like the
/// Settings app does. Only ever on the user's own change.
/// </summary>
internal sealed partial class WindowsPointerSettings : IPointerSettings
{
    public const int MinSpeed = 1, MaxSpeed = 20, MinScrollLines = 1, MaxScrollLines = 20, MinDoubleClickMs = 200, MaxDoubleClickMs = 900;

    private const uint SpiGetMouse = 0x0003, SpiSetMouse = 0x0004, SpiSetDoubleClickTime = 0x0020, SpiSetMouseButtonSwap = 0x0021,
        SpiGetWheelScrollLines = 0x0068, SpiSetWheelScrollLines = 0x0069, SpiGetMouseSpeed = 0x0070, SpiSetMouseSpeed = 0x0071;
    private const uint SpifUpdateIniFileAndSendChange = 0x01 | 0x02;
    private const int SmSwapButton = 23;

    public unsafe PointerValues Read()
    {
        int speed = 10;
        SystemParametersInfoW(SpiGetMouseSpeed, 0, (IntPtr)(&speed), 0);
        int* mouse = stackalloc int[3];
        bool acceleration = SystemParametersInfoW(SpiGetMouse, 0, (IntPtr)mouse, 0) && mouse[2] != 0;
        uint lines = 3;
        SystemParametersInfoW(SpiGetWheelScrollLines, 0, (IntPtr)(&lines), 0);
        // "One screen at a time" is uint.MaxValue; shown as the most lines the slider has.
        int scroll = lines > MaxScrollLines ? MaxScrollLines : (int)lines;
        return new PointerValues(Math.Clamp(speed, MinSpeed, MaxSpeed), acceleration, Math.Max(MinScrollLines, scroll),
            (int)GetDoubleClickTime(), GetSystemMetrics(SmSwapButton) != 0);
    }

    public void SetSpeed(int speed) =>
        SystemParametersInfoW(SpiSetMouseSpeed, 0, (IntPtr)Math.Clamp(speed, MinSpeed, MaxSpeed), SpifUpdateIniFileAndSendChange);

    public unsafe void SetAcceleration(bool on)
    {
        // Windows' own pair for "Enhance pointer precision": thresholds 6 and 10 with acceleration 1, or all off.
        int* mouse = stackalloc int[3];
        mouse[0] = on ? 6 : 0;
        mouse[1] = on ? 10 : 0;
        mouse[2] = on ? 1 : 0;
        SystemParametersInfoW(SpiSetMouse, 0, (IntPtr)mouse, SpifUpdateIniFileAndSendChange);
    }

    public void SetScrollLines(int lines) =>
        SystemParametersInfoW(SpiSetWheelScrollLines, (uint)Math.Clamp(lines, MinScrollLines, MaxScrollLines), IntPtr.Zero, SpifUpdateIniFileAndSendChange);

    public void SetDoubleClickMs(int ms) =>
        SystemParametersInfoW(SpiSetDoubleClickTime, (uint)Math.Clamp(ms, MinDoubleClickMs, MaxDoubleClickMs), IntPtr.Zero, SpifUpdateIniFileAndSendChange);

    public void SetSwapButtons(bool swap) =>
        SystemParametersInfoW(SpiSetMouseButtonSwap, swap ? 1u : 0u, IntPtr.Zero, SpifUpdateIniFileAndSendChange);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint action, uint uiParam, IntPtr pvParam, uint winIni);

    [LibraryImport("user32.dll")]
    private static partial uint GetDoubleClickTime();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);
}
