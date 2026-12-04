namespace VNotch.Services.Peripherals;

internal enum MouseBatteryAlert { Low, VeryLow, Full }

/// <summary>
/// When the mouse's battery reports call for a note: once at 15 % and once at 5 % while it runs down, and once when a
/// charge it was seen charging has finished. Charging or a battery back above the mark makes a note due again later.
/// </summary>
internal sealed class MouseBatteryAlerts
{
    public const int LowAt = 15, VeryLowAt = 5;
    /// <summary>The mouse's status byte: running on battery, fully charged, charging.</summary>
    public const byte Normal = 0x01, FullyCharged = 0x02, Charging = 0x03;

    /// <summary>Below this the closed notch shows the battery as a small ring (red from <see cref="LowAt"/> down).</summary>
    public const int RingBelow = 30;

    /// <summary>Whether the ring shows: running on battery and below <see cref="RingBelow"/>; charging hides it.</summary>
    public static bool ShowsRing(int percent, byte status) => status == Normal && percent is >= 0 and < RingBelow;

    private bool _lowShown, _veryLowShown, _sawCharging;

    public MouseBatteryAlert? Next(int percent, byte status)
    {
        if (status == Charging)
        {
            _sawCharging = true;
            _lowShown = _veryLowShown = false;
            return null;
        }
        if (status == FullyCharged)
        {
            // Only a charge seen happening: the first report after the receiver opens can claim 100 % on its own.
            if (!_sawCharging) return null;
            _sawCharging = false;
            return MouseBatteryAlert.Full;
        }
        if (percent > LowAt + 5) _lowShown = false;
        if (percent > VeryLowAt + 5) _veryLowShown = false;
        if (percent <= VeryLowAt && !_veryLowShown)
        {
            _veryLowShown = _lowShown = true;
            return MouseBatteryAlert.VeryLow;
        }
        if (percent <= LowAt && !_lowShown)
        {
            _lowShown = true;
            return MouseBatteryAlert.Low;
        }
        return null;
    }
}
