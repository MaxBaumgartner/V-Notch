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
    public void OpeningSomethingOverAGameRunsAtFullSpeed()
    {
        using var process = Process.GetCurrentProcess();
        var before = process.PriorityClass;
        try
        {
            ProcessBackgroundMode.EndWake();
            ProcessBackgroundMode.Set(true, ProcessPriorityPolicy.Normal);
            Assert.True(ProcessBackgroundMode.IsOn);

            ProcessBackgroundMode.WakeFor(TimeSpan.FromMinutes(1));
            process.Refresh();
            Assert.False(ProcessBackgroundMode.IsOn);
            Assert.Equal(ProcessPriorityClass.Normal, process.PriorityClass);

            // A shorter wake does not cut the longer one, and the game coming back to the front does not either.
            ProcessBackgroundMode.WakeFor(TimeSpan.FromMilliseconds(1));
            ProcessBackgroundMode.Set(false, ProcessPriorityPolicy.Normal);
            ProcessBackgroundMode.Set(true, ProcessPriorityPolicy.Normal);
            Assert.False(ProcessBackgroundMode.IsOn);

            ProcessBackgroundMode.EndWake();
            Assert.True(ProcessBackgroundMode.IsOn);
        }
        finally
        {
            ProcessBackgroundMode.EndWake();
            ProcessBackgroundMode.Set(false, ProcessPriorityPolicy.Normal);
            process.PriorityClass = before;
        }
    }

    [Fact]
    public void BackgroundModeComesBackByItselfWhileTheGameStaysInFront()
    {
        using var process = Process.GetCurrentProcess();
        var before = process.PriorityClass;
        try
        {
            ProcessBackgroundMode.EndWake();
            ProcessBackgroundMode.Set(true, ProcessPriorityPolicy.Normal);
            ProcessBackgroundMode.WakeFor(TimeSpan.FromMilliseconds(100));
            Assert.False(ProcessBackgroundMode.IsOn);
            Assert.True(SpinWait.SpinUntil(() => ProcessBackgroundMode.IsOn, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            ProcessBackgroundMode.EndWake();
            ProcessBackgroundMode.Set(false, ProcessPriorityPolicy.Normal);
            process.PriorityClass = before;
        }
    }

    [Fact]
    public void PrioritiesFromATaskSchedulerStartAreLifted()
    {
        using var process = Process.GetCurrentProcess();
        var before = process.PriorityClass;
        try
        {
            // What a scheduled task hands on: below-normal CPU, disk 1, memory 2.
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
            int io = 1;
            uint memory = 2;
            Assert.Equal(0, NtSetInformationProcess(process.Handle, 33, ref io, sizeof(int)));
            Assert.True(SetProcessInformation(process.Handle, 0, ref memory, sizeof(uint)));
            Assert.Equal((1, 2u), InheritedPriority.Read());

            InheritedPriority.RaiseToNormal();

            process.Refresh();
            Assert.Equal((2, 5u), InheritedPriority.Read());
            Assert.Equal(ProcessPriorityClass.Normal, process.PriorityClass);

            // Chosen on purpose: stays.
            process.PriorityClass = ProcessPriorityClass.AboveNormal;
            InheritedPriority.RaiseToNormal();
            process.Refresh();
            Assert.Equal(ProcessPriorityClass.AboveNormal, process.PriorityClass);
        }
        finally
        {
            int io = 2;
            uint memory = 5;
            _ = NtSetInformationProcess(process.Handle, 33, ref io, sizeof(int));
            _ = SetProcessInformation(process.Handle, 0, ref memory, sizeof(uint));
            process.PriorityClass = before;
        }
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(nint process, int informationClass, ref int information, int size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(nint process, int informationClass, ref uint information, uint size);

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
