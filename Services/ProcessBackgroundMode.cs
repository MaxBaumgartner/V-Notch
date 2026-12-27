using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VNotch.Services;

/// <summary>
/// Puts V-Notch in the background while a game is in front, like Task Manager's efficiency mode:
/// below-normal CPU priority and EcoQoS, so the game gets the cores and clocks. The keyboard hook threads
/// opt out (<see cref="KeepHookThreadFast"/>): every key press in the game waits for them, so they must
/// never queue behind the game.
/// </summary>
internal static partial class ProcessBackgroundMode
{
    private const int ProcessPowerThrottling = 4;
    private const int ThreadPowerThrottling = 3;
    private const uint ExecutionSpeed = 0x1;
    private const int ThreadPriorityTimeCritical = 15;

    private static readonly Lock s_gate = new();
    private static readonly Timer s_awakeOver = new(static _ => { lock (s_gate) Apply(); }, null, Timeout.Infinite, Timeout.Infinite);
    private static bool s_gameInFront;
    private static string? s_usualPriority;
    private static long s_awakeUntil;
    private static bool s_on;

    internal static bool IsOn => s_on;

    /// <param name="gameInFront">True while a game is in front.</param>
    /// <param name="usualPriority">The priority from the settings, restored when the game leaves.</param>
    internal static void Set(bool gameInFront, string? usualPriority)
    {
        lock (s_gate)
        {
            s_gameInFront = gameInFront;
            s_usualPriority = usualPriority;
            Apply();
        }
    }

    /// <summary>
    /// Full speed for a moment, game or not: Spotlight opens over the game, or an app is started. Waiting for
    /// the game to lose the foreground is too late for the first, and a new process takes over a lowered
    /// priority from the one that starts it and keeps it for good.
    /// </summary>
    internal static void WakeFor(TimeSpan time)
    {
        lock (s_gate)
        {
            s_awakeUntil = Math.Max(s_awakeUntil, Environment.TickCount64 + (long)time.TotalMilliseconds);
            Apply();
        }
    }

    /// <summary>For tests: ends a <see cref="WakeFor"/> early.</summary>
    internal static void EndWake()
    {
        lock (s_gate)
        {
            s_awakeUntil = 0;
            Apply();
        }
    }

    private static void Apply()
    {
        long awake = s_awakeUntil - Environment.TickCount64;
        if (s_gameInFront && awake > 0) s_awakeOver.Change(awake + 20, Timeout.Infinite);
        Switch(s_gameInFront && awake <= 0, s_usualPriority);
    }

    private static void Switch(bool on, string? usualPriority)
    {
        if (on == s_on) return;
        s_on = on;
        try
        {
            using (Process process = Process.GetCurrentProcess())
                process.PriorityClass = on ? ProcessPriorityClass.BelowNormal : ProcessPriorityPolicy.Resolve(usualPriority);

            // Off hands the decision back to Windows instead of forcing full speed.
            var state = new PowerThrottlingState { Version = 1, ControlMask = on ? ExecutionSpeed : 0, StateMask = on ? ExecutionSpeed : 0 };
            if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>()))
                RuntimeLog.Warn("GAME-MODE", $"EcoQoS could not be {(on ? "set" : "cleared")} (Win32={Marshal.GetLastPInvokeError()})");
        }
        catch (Exception ex)
        {
            RuntimeLog.Warn("GAME-MODE", $"Background mode could not be {(on ? "entered" : "left")}: {ex.Message}");
        }
    }

    /// <summary>
    /// Called on a low-level keyboard hook thread: top priority and never throttled. The hook procedures
    /// only take microseconds, so this costs the game nothing and keeps its key presses on time.
    /// </summary>
    internal static void KeepHookThreadFast()
    {
        try
        {
            nint thread = GetCurrentThread();
            _ = SetThreadPriority(thread, ThreadPriorityTimeCritical);
            var state = new PowerThrottlingState { Version = 1, ControlMask = ExecutionSpeed, StateMask = 0 };
            _ = SetThreadInformation(thread, ThreadPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
        }
        catch (Exception)
        {
            // Best effort: the hook works at normal priority too.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadInformation(nint thread, int informationClass, ref PowerThrottlingState information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadPriority(nint thread, int priority);
}
