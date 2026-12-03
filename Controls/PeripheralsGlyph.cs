using System.Windows.Media;

namespace VNotch.Controls;

/// <summary>A keyboard with a mouse beside it, for the mouse and keyboard tab in the nav bar and the tab settings.</summary>
public static class PeripheralsGlyph
{
    // On a 20×20 grid like the other tab icons, filled even-odd (F0): the keyboard's frame with two rows of keys and a
    // space bar inside, and the mouse's outline with its wheel.
    public const string PathData =
        "F0 M1.6,6 L12.4,6 C13.3,6 14,6.7 14,7.6 L14,13.4 C14,14.3 13.3,15 12.4,15 L1.6,15 C0.7,15 0,14.3 0,13.4 L0,7.6 C0,6.7 0.7,6 1.6,6 Z " +
        "M1.4,7.4 L12.6,7.4 L12.6,13.6 L1.4,13.6 Z " +
        "M2.4,8.4 L3.9,8.4 L3.9,9.9 L2.4,9.9 Z M4.9,8.4 L6.4,8.4 L6.4,9.9 L4.9,9.9 Z M7.4,8.4 L8.9,8.4 L8.9,9.9 L7.4,9.9 Z " +
        "M9.9,8.4 L11.6,8.4 L11.6,9.9 L9.9,9.9 Z M3.6,11.1 L10.4,11.1 L10.4,12.6 L3.6,12.6 Z " +
        "M17.3,4.5 C15.9,4.5 15,5.6 15,7 L15,12.8 C15,14.4 16,15.5 17.3,15.5 C18.6,15.5 19.6,14.4 19.6,12.8 L19.6,7 C19.6,5.6 18.7,4.5 17.3,4.5 Z " +
        "M17.3,5.8 C16.7,5.8 16.3,6.3 16.3,7 L16.3,12.8 C16.3,13.6 16.7,14.2 17.3,14.2 C17.9,14.2 18.3,13.6 18.3,12.8 L18.3,7 C18.3,6.3 17.9,5.8 17.3,5.8 Z " +
        "M16.95,6.6 L17.65,6.6 L17.65,8.8 L16.95,8.8 Z";

    public static Geometry Data { get; } = CreateData();

    private static Geometry CreateData()
    {
        var geometry = Geometry.Parse(PathData);
        geometry.Freeze();
        return geometry;
    }
}
