using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using VNotch.Controls;
using VNotch.Services;
using VNotch.Services.Orchestra;
using VNotch.Services.ClaudeCode;

namespace VNotch;

internal sealed class OrchestraGraphWindow : Window
{
    private readonly OrchestraGraphView _view;

    public OrchestraGraphWindow(OrchestraData data)
    {
        Title = "Orchestra";
        Width = 1120;
        Height = 820;
        MinWidth = 760;
        MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(14, 14, 17));
        Content = _view = new OrchestraGraphView(compact: false, data);
        SourceInitialized += (_, _) =>
        {
            const int useImmersiveDarkMode = 20;
            int enabled = 1;
            _ = Win32Interop.DwmSetWindowAttributeInt(new WindowInteropHelper(this).Handle, useImmersiveDarkMode, ref enabled);
        };
    }

    public Func<ClaudeLimitWindow?>? ReadClaudeLimit
    {
        get => _view.ReadClaudeLimit;
        set => _view.ReadClaudeLimit = value;
    }

    public void Update(OrchestraSnapshot snapshot) => _view.Update(snapshot);
    public void UpdateClaudeSessions(IReadOnlyList<ClaudeSession> sessions) => _view.UpdateClaudeSessions(sessions);

    public void ShowSelectionFrom(OrchestraGraphView compactView) => _view.ShowSelectionFrom(compactView);
}
