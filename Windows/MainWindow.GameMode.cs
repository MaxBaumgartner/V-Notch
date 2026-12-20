using VNotch.Models;
using VNotch.Services;

namespace VNotch;

public partial class MainWindow
{
    private const string GameModeLogTag = "GAME-MODE";

    // A game in front: the notch has already slid away and left the screen (fullscreen parking); here V-Notch
    // itself steps back so the game gets the CPU. Alt-Tab out of the game brings everything back at once.
    private void FullscreenController_GameInFrontChanged(bool inFront)
    {
        RuntimeLog.Log(GameModeLogTag, inFront
            ? $"Game in front ({TaskbarReveal.Describe(Win32Interop.GetForegroundWindow())}): notch away, efficiency mode on"
            : "No game in front: back to normal");
        ProcessBackgroundMode.Set(inFront, _settings.ProcessPriority);
    }

    private static bool GameModeChanged(NotchSettings oldSettings, NotchSettings newSettings) =>
        oldSettings.GameMode != newSettings.GameMode
        || !string.Equals(oldSettings.GameApps, newSettings.GameApps, System.StringComparison.Ordinal);
}
