using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VNotch.Services;

/// <summary>
/// Task Scheduler starts its programs in the background: below-normal CPU, low disk and low memory priority.
/// Every process hands these on to the ones it starts, so when a scheduled task (a watchdog, an autostart task)
/// starts V-Notch, all apps opened from Spotlight load slowly for as long as they run. Called once at startup.
/// </summary>
internal static partial class InheritedPriority
{
    private const int ProcessIoPriority = 33;
    private const int IoPriorityNormal = 2;
    private const int ProcessMemoryPriority = 0;
    private const uint MemoryPriorityNormal = 5;

    /// <summary>Lifts what is below normal back to normal; anything normal or higher stays as it is.</summary>
    /// <returns>What was lifted, for the log (which does not run yet at this point), or null.</returns>
    internal static string? RaiseToNormal()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            ProcessPriorityClass cpu = process.PriorityClass;
            (int io, uint memory) = Read();
            bool lowCpu = cpu is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle;
            bool lowIo = io is >= 0 and < IoPriorityNormal;
            bool lowMemory = memory < MemoryPriorityNormal;
            if (!lowCpu && !lowIo && !lowMemory) return null;

            if (lowCpu) process.PriorityClass = ProcessPriorityClass.Normal;
            if (lowIo)
            {
                int normal = IoPriorityNormal;
                _ = NtSetInformationProcess(GetCurrentProcess(), ProcessIoPriority, ref normal, sizeof(int));
            }
            if (lowMemory)
            {
                uint normal = MemoryPriorityNormal;
                _ = SetProcessInformation(GetCurrentProcess(), ProcessMemoryPriority, ref normal, sizeof(uint));
            }

            (int ioNow, uint memoryNow) = Read();
            return $"Started in the background (cpu {cpu}, disk {io}, memory {memory}); now disk {ioNow}, memory {memoryNow}";
        }
        catch (Exception ex)
        {
            return $"Background priorities could not be lifted: {ex.Message}";
        }
    }

    /// <summary>Disk (2 = normal, -1 = unknown) and memory priority (5 = normal) of this process.</summary>
    internal static (int Io, uint Memory) Read()
    {
        if (NtQueryInformationProcess(GetCurrentProcess(), ProcessIoPriority, out int io, sizeof(int), out _) != 0) io = -1;
        if (!GetProcessInformation(GetCurrentProcess(), ProcessMemoryPriority, out uint memory, sizeof(uint))) memory = MemoryPriorityNormal;
        return (io, memory);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(nint process, int informationClass, out int information, int size, out int returned);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetInformationProcess(nint process, int informationClass, ref int information, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(nint process, int informationClass, out uint information, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int informationClass, ref uint information, uint size);
}
