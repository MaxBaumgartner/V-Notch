using VNotch.Models;

namespace VNotch.Services;

/// <summary>
/// Tabs only this fork has. Kept out of the settings migrator, whose versions belong to upstream: a saved tab order
/// without one of them gets it once, next to its neighbour and shown (Roblox after the school tab, the mouse and
/// keyboard tab after Roblox). Once the order names a tab, it is left alone, so hiding it in the settings stays hidden.
/// </summary>
internal static class ForkTabs
{
    public const string Roblox = "Roblox";
    public const string Peripherals = "Peripherals";

    /// <summary>Every fork tab, in the order they join.</summary>
    public static readonly IReadOnlyList<string> All = [Roblox, Peripherals];

    /// <returns>True when it changed the settings.</returns>
    public static bool AddRobloxOnce(NotchSettings settings) => AddOnce(settings, Roblox, "School");

    /// <returns>True when it changed the settings.</returns>
    public static bool AddPeripheralsOnce(NotchSettings settings) => AddOnce(settings, Peripherals, Roblox);

    /// <returns>True when it changed the settings.</returns>
    public static bool AddAllOnce(NotchSettings settings) => AddRobloxOnce(settings) | AddPeripheralsOnce(settings);

    private static bool AddOnce(NotchSettings settings, string tab, string anchor)
    {
        var order = Tabs(settings.NavTabOrder);
        if (order.Contains(tab, StringComparer.OrdinalIgnoreCase)) return false;
        settings.NavTabOrder = string.Join(",", After(order, anchor, tab));
        var visible = Tabs(settings.VisibleNavTabs);
        if (!visible.Contains(tab, StringComparer.OrdinalIgnoreCase)) settings.VisibleNavTabs = string.Join(",", After(visible, anchor, tab));
        return true;
    }

    private static List<string> Tabs(string? list) =>
        [.. (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static List<string> After(List<string> tabs, string anchor, string tab)
    {
        int at = tabs.FindIndex(t => string.Equals(t, anchor, StringComparison.OrdinalIgnoreCase));
        tabs.Insert(at >= 0 ? at + 1 : tabs.Count, tab);
        return tabs;
    }
}
