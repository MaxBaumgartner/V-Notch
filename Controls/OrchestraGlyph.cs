using System.Windows.Media;

namespace VNotch.Controls;

public static class OrchestraGlyph
{
    public const string PathData =
        "M5 0H11V5H8.75V7H14.75V11H17V16H11V11H13.25V8.5H2.75V11H5V16H-1V11H1.25V7H7.25V5H5Z";

    public static Geometry Data { get; } = CreateGeometry();

    private static Geometry CreateGeometry()
    {
        var geometry = Geometry.Parse(PathData);
        geometry.Freeze();
        return geometry;
    }
}
