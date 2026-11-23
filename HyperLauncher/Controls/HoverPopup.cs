using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperLauncher.Composition;
using HyperLauncher.ViewModels;
using HyperSDK.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher.Controls;

/// <summary>保留浮层的绘制直到淡出结束，开始淡出时立即释放鼠标命中。</summary>
public sealed class HoverPopup : Popup
{
    public static readonly StyledProperty<bool> IsShownProperty =
        AvaloniaProperty.Register<HoverPopup, bool>(nameof(IsShown));

    public static readonly StyledProperty<TimeSpan> FadeDurationProperty =
        AvaloniaProperty.Register<HoverPopup, TimeSpan>(nameof(FadeDuration), TimeSpan.FromMilliseconds(200));

    private IDisposable? _pendingClose;
    private TimeSpan _transitionDuration;
    private bool _restoreHitTesting;

    public HoverPopup()
    {
        TakesFocusFromNativeControl = false;
        WindowManagerAddShadowHint = false;
        Closed += (_, _) =>
        {
            CancelClose();
            RestoreHitTesting();
            SetCurrentValue(IsShownProperty, false);
        };
    }

    public bool IsShown
    {
        get => GetValue(IsShownProperty);
        set => SetValue(IsShownProperty, value);
    }

    public TimeSpan FadeDuration
    {
        get => GetValue(FadeDurationProperty);
        set => SetValue(FadeDurationProperty, value);
    }

    public void Dismiss()
    {
        CancelClose();
        SetCurrentValue(IsOpenProperty, false);
        SetCurrentValue(IsShownProperty, false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsShownProperty)
            UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        CancelClose();
        if (Child is not { } surface || (!IsShown && !IsOpen)) return;

        var reduceMotion = AppHost.IsBuilt && AppHost.Services.GetRequiredService<ISettingsService>().Launcher.ReduceMotion;
        var duration = Motion.IsReduced(reduceMotion) ? TimeSpan.Zero : FadeDuration;
        if (IsShown && !IsOpen)
        {
            if (PlacementTarget?.IsAttachedToVisualTree() != true) return;
            surface.Transitions = null;
            surface.Opacity = 0;
            SetCurrentValue(IsOpenProperty, true);
        }

        if (IsShown) RestoreHitTesting();
        else if (IsHitTestVisible)
        {
            _restoreHitTesting = true;
            SetCurrentValue(IsHitTestVisibleProperty, false);
        }

        if (duration == TimeSpan.Zero)
        {
            surface.Transitions = null;
        }
        else if (surface.Transitions is null || _transitionDuration != duration)
        {
            _transitionDuration = duration;
            surface.Transitions =
            [
                new DoubleTransition { Property = OpacityProperty, Duration = duration, Easing = new SplineEasing(0.4, 0, 0.2, 1) }
            ];
        }

        surface.Opacity = IsShown ? 1 : 0;
        if (IsShown) return;

        if (duration == TimeSpan.Zero) SetCurrentValue(IsOpenProperty, false);
        else _pendingClose = DispatcherTimer.RunOnce(() => SetCurrentValue(IsOpenProperty, false), duration);
    }

    private void CancelClose()
    {
        _pendingClose?.Dispose();
        _pendingClose = null;
    }

    private void RestoreHitTesting()
    {
        if (!_restoreHitTesting) return;
        _restoreHitTesting = false;
        SetCurrentValue(IsHitTestVisibleProperty, true);
    }
}
