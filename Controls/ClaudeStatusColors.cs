using System.Windows.Media;
using VNotch.Services;
using VNotch.Services.ClaudeCode;

namespace VNotch.Controls;

/// <summary>The colour of a Claude session's state in pills and the live card.</summary>
internal static class ClaudeStatusColors
{
    private static readonly Brush Working = Paint(0xD4, 0x9A, 0x82);
    private static readonly Brush Waiting = Paint(0xD6, 0xB0, 0x7E);
    private static readonly Brush Done = Paint(0x9B, 0xC7, 0xBC);

    internal static Brush Of(ClaudeSessionStatus status) => status switch
    {
        ClaudeSessionStatus.Working => Working,
        ClaudeSessionStatus.Waiting => Waiting,
        ClaudeSessionStatus.Done => Done,
        _ => UiPalette.SecondaryBrush
    };

    private static Brush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
