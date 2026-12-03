using System.Globalization;

namespace VNotch.Services.Peripherals;

/// <summary>A shooter's sensitivity scale: how many degrees one count of the mouse turns at sensitivity 1.</summary>
internal sealed record SensGame(string Name, double Yaw, double TypicalSens);

/// <summary>
/// Mouse sensitivity across games: eDPI (DPI × in-game sensitivity), the distance for a full turn, and the
/// sensitivity that feels the same in another game (same distance per turn).
/// </summary>
internal static class SensMath
{
    public static readonly IReadOnlyList<SensGame> Games =
    [
        new("Valorant", 0.07, 0.4),
        new("CS2", 0.022, 1.25),
        new("Apex", 0.022, 1.5),
        new("Overwatch 2", 0.0066, 4.5)
    ];

    public static double Edpi(int dpi, double sens) => dpi * sens;

    /// <summary>Centimetres of mouse travel for a full 360° turn; 0 when DPI or sensitivity is not set.</summary>
    public static double CmPer360(int dpi, double sens, double yaw) => dpi <= 0 || sens <= 0 || yaw <= 0 ? 0 : 360.0 / (yaw * sens * dpi) * 2.54;

    /// <summary>The sensitivity in <paramref name="to"/> that turns as far per centimetre as <paramref name="sens"/> in <paramref name="from"/>.</summary>
    public static double Convert(double sens, SensGame from, SensGame to) => sens * from.Yaw / to.Yaw;

    /// <summary>A sensitivity typed with a point or a comma ("0.4", "0,4"); positive and at most 100.</summary>
    public static bool TryParse(string? text, out double sens)
    {
        sens = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string normal = text.Trim().Replace(',', '.');
        return double.TryParse(normal, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out sens) && sens is > 0 and <= 100;
    }
}
