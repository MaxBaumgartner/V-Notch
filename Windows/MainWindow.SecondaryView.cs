using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using VNotch.Models;
using VNotch.Services;
using static VNotch.Services.AnimationPrimitives;

namespace VNotch;

public partial class MainWindow
{
    private void NotchWrapper_MouseWheel(object sender, MouseWheelEventArgs e)
    {

        if (_isAudioView && e.OriginalSource is Visual v && AudioScrollViewer != null && v.IsDescendantOf(AudioScrollViewer))
        {
            return;
        }

        if (!_isExpanded && !_isAnimating)
        {
            if (_settings.EnableHoverExpand) return;

            if (_isGestureActive)
            {
                e.Handled = true;
                return;
            }

            e.Handled = true;
            if (TryGetCompactVolumeWheelDelta(e.Delta, out int volumeDelta))
            {
                AdjustVolumeByScroll(volumeDelta);
            }
            return;
        }

        if (!_isExpanded || _isAnimating) return;
        if (e.Handled) return;

        // The wheel no longer flips between tabs (too easy to trigger while scrolling a list);
        // lists inside a tab still scroll, and tabs change with the nav icons.
        e.Handled = true;
    }

    private void SecondaryContent_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void NavIconsPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void HomeIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if ((_isCameraView || _isAiUsageView || _isClaudeView || _isPiView || _isSchoolView || _isRobloxView || _isPeripheralsView || IsOrchestraView) && !_isAnimating) { SwitchToPrimaryView(); return; }
        if (_isAudioView && !_isAnimating)
        {
            SwitchFromAudioToPrimaryView();
        }
        else if (_isTimerView && !_isAnimating)
        {
            SwitchFromTimerToPrimaryView();
        }
        else if (_isSecondaryView && !_isAnimating)
        {
            StopCameraPreviewForViewExit();
            SwitchToPrimaryView();
        }
    }

    private void ClipboardIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_isSecondaryView && !_isAnimating)
        {
            SwitchToSecondaryView();
        }
    }

    private void AiUsageIconButton_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SwitchToAiUsageView();
    }

    internal void SwitchToAiUsageView()
    {
        if (!_isAiUsageView && !_isAnimating)
        {
            _transitionCoordinator.RequestView(NotchView.AiUsage, "SwitchToAiUsageView");
        }
    }

    private void SwitchToSecondaryView(long? transitionId = null)
    {
        if (transitionId == null) _transitionCoordinator.RequestView(NotchView.Secondary, "SwitchToSecondaryView");
        else ExpandNotch(transitionId, targetView: NotchView.Secondary);
    }

    private void SwitchToPrimaryView(long? transitionId = null)
    {
        if (transitionId == null) _transitionCoordinator.RequestView(NotchView.Media, "SwitchToPrimaryView");
        else ExpandNotch(transitionId, targetView: NotchView.Media);
    }


    private void AnimateNavIconOpacity(FrameworkElement? icon, double targetOpacity, bool animate)
    {
        if (icon == null) return;

        // An old HoldEnd clock overrides local opacity, even when the icon
        // currently looks correct. Remove it before applying the new state.
        double currentOpacity = icon.Opacity;
        icon.BeginAnimation(UIElement.OpacityProperty, null);
        icon.Opacity = targetOpacity;

        if (!animate || AnimationConfig.ReduceMotion || !SystemParameters.ClientAreaAnimation ||
            Math.Abs(currentOpacity - targetOpacity) < 0.01)
            return;

        var anim = new DoubleAnimation
        {
            From = currentOpacity,
            To = targetOpacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = _easeAppleOut,
            FillBehavior = FillBehavior.Stop
        };
        Timeline.SetDesiredFrameRate(anim, VNotch.Services.AnimationConfig.TargetFps);
        icon.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private VNotch.Models.NotchView? _navigationVisualTarget;

    private void UpdateNavIconsActiveState(bool animate = true)
    {
        UpdateCompactTabStatus();
        if (HomeIconButton == null || ClipboardIconButton == null || TimerIconButton == null || AudioIconButton == null)
            return;


        NotchView fallbackView = NotchView.Media;
        if (_isAiUsageView) fallbackView = NotchView.AiUsage;
        else if (_isCameraView) fallbackView = NotchView.Camera;
        else if (_isClaudeView) fallbackView = NotchView.Claude;
        else if (_isPiView) fallbackView = NotchView.Pi;
        else if (_isSchoolView) fallbackView = NotchView.School;
        else if (_isRobloxView) fallbackView = NotchView.Roblox;
        else if (_isPeripheralsView) fallbackView = NotchView.Peripherals;
        else if (IsOrchestraView) fallbackView = NotchView.Orchestra;
        else if (_isAudioView) fallbackView = NotchView.AudioMixer;
        else if (_isTimerView) fallbackView = NotchView.Timer;
        else if (_isSecondaryView) fallbackView = NotchView.Secondary;
        var target = _navigationVisualTarget ?? fallbackView;
        UpdateNavSelection(target, animate);
        double homeTarget = target == NotchView.Media ? 1 : 0.45;
        double clipboardTarget = target == NotchView.Secondary ? 1 : 0.45;
        double timerTarget = target == NotchView.Timer ? 1 : 0.45;
        double audioTarget = target == NotchView.AudioMixer ? 1 : 0.45;
        if (_navDragItem != CameraIconButton) AnimateNavIconOpacity(CameraIconButton, target == NotchView.Camera ? 1 : 0.45, animate);
        // Brighter while a session waits, so its badge reads from the other tabs.
        if (_navDragItem != ClaudeIconButton) AnimateNavIconOpacity(ClaudeIconButton, target == NotchView.Claude ? 1 : _isClaudeWaiting ? 0.85 : 0.45, animate);
        if (_navDragItem != PiIconButton) AnimateNavIconOpacity(PiIconButton, target == NotchView.Pi ? 1 : 0.45, animate);
        if (_navDragItem != SchoolIconButton) AnimateNavIconOpacity(SchoolIconButton, target == NotchView.School ? 1 : 0.45, animate);
        if (_navDragItem != RobloxIconButton) AnimateNavIconOpacity(RobloxIconButton, target == NotchView.Roblox ? 1 : 0.45, animate);
        if (_navDragItem != PeripheralsIconButton) AnimateNavIconOpacity(PeripheralsIconButton, target == NotchView.Peripherals ? 1 : 0.45, animate);
        if (_navDragItem != OrchestraIconButton) AnimateNavIconOpacity(OrchestraIconButton, target == NotchView.Orchestra ? 1 : 0.45, animate);
        if (_navDragItem != AiUsageIconButton) AnimateNavIconOpacity(AiUsageIconButton, target == NotchView.AiUsage ? 1 : 0.45, animate);

        // Only update opacity on items not currently being dragged by the user
        if (_navDragItem != HomeIconButton) AnimateNavIconOpacity(HomeIconButton, homeTarget, animate);
        if (_navDragItem != ClipboardIconButton) AnimateNavIconOpacity(ClipboardIconButton, clipboardTarget, animate);
        if (_navDragItem != TimerIconButton) AnimateNavIconOpacity(TimerIconButton, timerTarget, animate);
        if (_navDragItem != AudioIconButton) AnimateNavIconOpacity(AudioIconButton, audioTarget, animate);


    }
}
