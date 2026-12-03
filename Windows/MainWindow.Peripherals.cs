using System.Windows.Input;
using VNotch.Models;
using VNotch.Services.Peripherals;

namespace VNotch;

public partial class MainWindow
{
    // This fork's mouse and keyboard tab: the Attack Shark X11's settings and Windows' mouse settings.
    private bool _isPeripheralsView;
    private X11Mouse? _mouse;

    private void InitializePeripherals()
    {
        _mouse = new X11Mouse();
        PeripheralsCenter.AttachPeripherals(_mouse, new WindowsPointerSettings());
        PeripheralsCenter.AttachBackdrop(PeripheralsBackdrop);
        PeripheralsCenter.ContentHeightChanged += OnPeripheralsContentHeightChanged;
    }

    private void DisposePeripherals()
    {
        PeripheralsCenter.ContentHeightChanged -= OnPeripheralsContentHeightChanged;
        PeripheralsCenter.Dispose();
        _mouse?.Dispose();
        _mouse = null;
    }

    private void PeripheralsIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_isPeripheralsView) NavigateToNotchView(NotchView.Peripherals);
    }
}
