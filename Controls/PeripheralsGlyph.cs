using System.Windows.Media;

namespace VNotch.Controls;

/// <summary>A mouse, for the mouse and keyboard tab in the nav bar and the tab settings.</summary>
public static class PeripheralsGlyph
{
    // On a 20×20 grid like the other tab icons, filled even-odd (F0): the body's outline, the seam from the top and
    // the wheel inside it.
    public const string PathData =
        "F0 M10,1 C6.4,1 4,3.6 4,7 L4,13 C4,16.4 6.6,19 10,19 C13.4,19 16,16.4 16,13 L16,7 C16,3.6 13.6,1 10,1 Z " +
        "M10,2.6 C7.3,2.6 5.6,4.6 5.6,7 L5.6,13 C5.6,15.5 7.5,17.4 10,17.4 C12.5,17.4 14.4,15.5 14.4,13 L14.4,7 C14.4,4.6 12.7,2.6 10,2.6 Z " +
        "M9.4,2.6 L10.6,2.6 L10.6,4.6 L9.4,4.6 Z M9.1,4.6 L10.9,4.6 L10.9,8.2 L9.1,8.2 Z";

    public static Geometry Data { get; } = CreateData();

    private static Geometry CreateData()
    {
        var geometry = Geometry.Parse(PathData);
        geometry.Freeze();
        return geometry;
    }
}
