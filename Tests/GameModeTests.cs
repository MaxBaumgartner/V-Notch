using System.Diagnostics;
using VNotch.Controllers;
using VNotch.Models;
using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

public sealed class GameModeTests
{
    [Theory]
    [InlineData("VALORANTUnrealWindow", "VALORANT-Win64-Shipping")]
    [InlineData("UnrealWindow", "SomeShooter-Win64-Shipping")]
    [InlineData("UnityWndClass", "IndieGame")]
    [InlineData("Valve001", "hl2")]
    [InlineData("WINDOWSCLIENT", "RobloxPlayerBeta")]
    [InlineData("GLFW30", "javaw")]
    [InlineData("SDL_app", "cs2")]
    [InlineData("SomeWindow", "RobloxPlayerBeta.exe")]
    public void GamesAreRecognised(string className, string processName) =>
        Assert.True(GameWindows.IsGame(className, processName, GameWindows.DefaultApps));

    [Theory]
    [InlineData("Chrome_WidgetWin_1", "chrome")]
    [InlineData("Chrome_WidgetWin_1", "Discord")]
    [InlineData("Chrome_WidgetWin_1", "Riot Client")]
    [InlineData("CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal")]
    [InlineData("SDL_app", "scrcpy")]
    [InlineData("UnrealWindow", "UnrealEditor")]
    [InlineData("Qt5152QWindowIcon", "RobloxStudioBeta")]
    [InlineData("", "")]
    public void AppsAreNoGames(string className, string processName) =>
        Assert.False(GameWindows.IsGame(className, processName, GameWindows.DefaultApps));

    [Fact]
    public void ExtraGamesCanBeListed()
    {
        Assert.False(GameWindows.IsGame("MyEngineWindow", "MyGame", GameWindows.DefaultApps));
        Assert.True(GameWindows.IsGame("MyEngineWindow", "MyGame", GameWindows.DefaultApps + "; MyGame.exe"));
        Assert.True(GameWindows.IsListed("mygame", "Other, MyGame"));
    }

    [Fact]
    public void GameModeIsOnByDefault()
    {
        var settings = new NotchSettings();
        Assert.True(settings.GameMode);
        Assert.Equal(GameWindows.DefaultApps, settings.GameApps);
    }

    [Fact]
    public void BackgroundModeLowersThePriorityAndGivesItBack()
    {
        using var process = Process.GetCurrentProcess();
        var before = process.PriorityClass;
        try
        {
            ProcessBackgroundMode.Set(true, ProcessPriorityPolicy.Normal);
            process.Refresh();
            Assert.Equal(ProcessPriorityClass.BelowNormal, process.PriorityClass);
            ProcessBackgroundMode.Set(false, ProcessPriorityPolicy.Normal);
            process.Refresh();
            Assert.Equal(ProcessPriorityClass.Normal, process.PriorityClass);
        }
        finally
        {
            ProcessBackgroundMode.Set(false, ProcessPriorityPolicy.Normal);
            process.PriorityClass = before;
        }
    }

    [Fact]
    public void TheDetectorKnowsWhileWinIsHeld()
    {
        // The mouse hook for Win+click is only installed while this is true.
        var detector = new WinKeyTapDetector();
        Assert.False(detector.IsWinDown);
        detector.Process(WinKeyTapDetector.VkLWin, true);
        Assert.True(detector.IsWinDown);
        detector.Process(0x45, true);
        Assert.True(detector.IsWinDown);
        detector.Process(WinKeyTapDetector.VkLWin, false);
        Assert.False(detector.IsWinDown);
    }
}
