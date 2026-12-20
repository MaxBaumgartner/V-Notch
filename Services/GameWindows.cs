using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using static VNotch.Services.Win32Interop;

namespace VNotch.Services;

/// <summary>
/// Tells a game window from everything else, so V-Notch can step back while a game is in front.
/// Engines name their windows the same in every game (Unreal, Unity, Source, Roblox, Minecraft); on top of
/// that come known game processes and whatever is listed in <c>GameApps</c>. A frameless app such as Discord
/// or a maximised browser is never a game here, however much of the screen it covers.
/// </summary>
internal static class GameWindows
{
    internal const string DefaultApps =
        "VALORANT-Win64-Shipping;RobloxPlayerBeta;cs2;csgo;FortniteClient-Win64-Shipping;r5apex;r5apex_dx12;" +
        "Overwatch;GenshinImpact;League of Legends;RocketLeague;Minecraft.Windows";

    // Window classes that only game engines use: Unreal names its window "<Game>UnrealWindow" or "UnrealWindow".
    private static readonly HashSet<string> EngineClasses = new(StringComparer.Ordinal)
    {
        "UnityWndClass", // Unity players (the editor uses other classes)
        "Valve001",      // Source games
        "WINDOWSCLIENT", // Roblox player
        "GLFW30",        // Minecraft Java and other LWJGL games
    };

    // Editors share the engine's window class but are work, not play.
    private static readonly string[] Editors = ["UnrealEditor", "UE4Editor", "RobloxStudio", "Unity"];

    private sealed record Answer(IntPtr Window, uint ProcessId, string? Apps, bool IsGame);

    // The foreground poll asks about the same window over and over.
    private static Answer? s_last;

    internal static bool IsGameClass(string? className) =>
        !string.IsNullOrEmpty(className)
        && (EngineClasses.Contains(className) || className.EndsWith("UnrealWindow", StringComparison.Ordinal));

    internal static bool IsListed(string? processName, string? apps)
    {
        string name = WithoutExe(processName);
        if (name.Length == 0 || string.IsNullOrWhiteSpace(apps)) return false;
        foreach (string entry in apps.Split([';', ',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (string.Equals(WithoutExe(entry), name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool IsGame(string? className, string? processName, string? apps)
    {
        string name = WithoutExe(processName);
        foreach (string editor in Editors)
            if (name.StartsWith(editor, StringComparison.OrdinalIgnoreCase)) return false;
        return IsGameClass(className) || IsListed(name, apps);
    }

    /// <summary>Whether this top-level window belongs to a game. Cheap enough for a foreground poll.</summary>
    internal static bool IsGame(IntPtr window, string? apps)
    {
        if (window == IntPtr.Zero) return false;
        _ = GetWindowThreadProcessId(window, out uint processId);
        var last = Volatile.Read(ref s_last);
        if (last != null && last.Window == window && last.ProcessId == processId && ReferenceEquals(last.Apps, apps))
            return last.IsGame;

        var className = new StringBuilder(256);
        _ = GetClassName(window, className, className.Capacity);
        string processName = processId == 0 ? "" : ProcessNameResolver.TryGetName(processId) ?? "";
        bool game = IsGame(className.ToString(), processName, apps);
        Volatile.Write(ref s_last, new Answer(window, processId, apps, game));
        return game;
    }

    private static string WithoutExe(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
