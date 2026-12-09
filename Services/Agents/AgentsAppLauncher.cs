using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace VNotch.Services.Agents;

/// <summary>Starts the Agents app; a second start only brings its window forward (the app is single-instance).</summary>
internal static class AgentsAppLauncher
{
    public static string ExePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Agents", "Agents.exe");

    /// <summary>False when the app is not installed or could not be started.</summary>
    public static bool Open()
    {
        if (!File.Exists(ExePath)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(ExePath)! })?.Dispose();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
