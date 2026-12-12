using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Reeled.Models;
using Windows.UI;

namespace Reeled.Views;

/// <summary>
/// On-screen display: large text with a soft shadow over a neutral dark gradient band.
/// Animates cleanly on appear/disappear (without bouncing on every incremental step), and smoothly
/// transitions the detail sub-line when it appears or disappears.
/// </summary>
public sealed partial class PlayerPage
{
    private Storyboard? _osdShowStoryboard;
    private Storyboard? _osdHideStoryboard;
    private Storyboard? _osdDetailStoryboard;
    private DispatcherTimer? _osdHideTimer;
    private DispatcherTimer? _osdSafetyTimer;
    private Grid? _osdDetailWrapper;
    private TranslateTransform? _osdDetailTranslate;
    private bool _osdDetailShown;
    // Bumped by every new toast and by HideOsdNow; a late timer tick or Completed handler from an older
    // toast sees a different value and does nothing
    private int _osdGeneration;
    private bool _osdShadowReady;
    private OsdPosition _osdAppliedPosition = (OsdPosition)(-1);

    private static readonly Color OsdNeutralBase = Color.FromArgb(255, 12, 14, 18);

    private void UpdateOsdToast(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => UpdateOsdToast(message));
            return;
        }
        var prefs = Storage.CurrentSettings.Osd ?? new OsdPreferences();

        ApplyOsdLayout(prefs);
        EnsureOsdShadow();

        OsdToastText.Text = message;
        OsdToastText.FontSize = Math.Clamp(prefs.FontSize, 24, 96);

        string? detail = prefs.ShowDetails ? ViewModel.OsdDetail : null;
        bool hasDetail = !string.IsNullOrEmpty(detail);
        OsdDetailText.FontSize = Math.Clamp(prefs.FontSize * 0.36, 12, 32);

        OsdGradient.Visibility = prefs.ShowBackdrop ? Visibility.Visible : Visibility.Collapsed;
        ApplyNeutralOsdGradient();

        bool firstShow = OsdToastContainer.Visibility != Visibility.Visible || OsdToastContainer.Opacity < 0.05;

        // Drop everything the previous toast left running.
        int generation = CancelOsdAnimations();

        // Update sub-text smoothly without snapping when OSD is already up
        UpdateOsdDetail(detail, hasDetail, immediate: firstShow, generation);

        if (firstShow)
        {
            var sb = new Storyboard();
            OsdToastContainer.Opacity = 0;
            OsdToastContainer.Visibility = Visibility.Visible;
            sb.Children.Add(Helpers.Motion.Spline(OsdToastContainer, "Opacity", 1, Helpers.Motion.Short, from: 0));
            double rise = prefs.Position == OsdPosition.Bottom ? -10 : 10;
            sb.Children.Add(Helpers.Motion.Spline(OsdContentTranslation, "Y", 0, Helpers.Motion.Medium, from: -rise));
            sb.Completed += (s, e) =>
            {
                if (generation != _osdGeneration) return;
                sb.Stop();
                _osdShowStoryboard = null;
                OsdToastContainer.Opacity = 1;
                OsdContentTranslation.Y = 0;
            };
            _osdShowStoryboard = sb;
            StartOsdHideTimer(prefs.DurationMs, generation);
            try
            {
                Helpers.Motion.BeginExact(sb);
            }
            catch (Exception ex)
            {
                Helpers.Log.Error("OsdShow", ex);
                OsdToastContainer.Opacity = 1;
                OsdContentTranslation.Y = 0;
            }
        }
        else
        {
            // Already visible: update in place cleanly with zero bounce
            OsdToastContainer.Opacity = 1;
            OsdContentTranslation.Y = 0;
            StartOsdHideTimer(prefs.DurationMs, generation);
        }
    }

    private void UpdateOsdDetail(string? detail, bool show, bool immediate, int generation)
    {
        FrameworkElement target = (FrameworkElement?)_osdDetailWrapper ?? OsdDetailText;
        _osdDetailTranslate ??= new TranslateTransform();
        if (target.RenderTransform is not TranslateTransform) target.RenderTransform = _osdDetailTranslate;

        if (show)
        {
            OsdDetailText.Text = detail ?? string.Empty;
        }

        if (immediate || Helpers.Motion.IsReduced)
        {
            _osdDetailStoryboard?.Stop();
            _osdDetailStoryboard = null;
            _osdDetailShown = show;
            OsdDetailText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            target.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            target.Opacity = show ? 1 : 0;
            _osdDetailTranslate.Y = 0;
            if (!show) OsdDetailText.Text = string.Empty;
            return;
        }

        if (show == _osdDetailShown)
        {
            if (show)
            {
                target.Opacity = 1;
                _osdDetailTranslate.Y = 0;
            }
            return;
        }

        _osdDetailShown = show;
        _osdDetailStoryboard?.Stop();
        var sb = new Storyboard();

        if (show)
        {
            OsdDetailText.Visibility = Visibility.Visible;
            target.Visibility = Visibility.Visible;
            double fromOpacity = target.Opacity;
            sb.Children.Add(Helpers.Motion.Spline(target, "Opacity", 1, Helpers.Motion.Short, from: fromOpacity));
            sb.Children.Add(Helpers.Motion.Spline(_osdDetailTranslate, "Y", 0, Helpers.Motion.Short, from: 6));
            sb.Completed += (s, e) =>
            {
                if (!ReferenceEquals(_osdDetailStoryboard, sb)) return;
                _osdDetailStoryboard = null;
                sb.Stop();
                target.Opacity = 1;
                _osdDetailTranslate.Y = 0;
            };
        }
        else
        {
            sb.Children.Add(Helpers.Motion.Spline(target, "Opacity", 0, 140, from: target.Opacity, accelerate: true));
            sb.Children.Add(Helpers.Motion.Spline(_osdDetailTranslate, "Y", -4, 140, from: _osdDetailTranslate.Y, accelerate: true));
            sb.Completed += (s, e) =>
            {
                if (!ReferenceEquals(_osdDetailStoryboard, sb)) return;
                _osdDetailStoryboard = null;
                sb.Stop();
                if (!_osdDetailShown)
                {
                    target.Opacity = 0;
                    _osdDetailTranslate.Y = 0;
                    OsdDetailText.Visibility = Visibility.Collapsed;
                    target.Visibility = Visibility.Collapsed;
                    OsdDetailText.Text = string.Empty;
                }
            };
        }

        _osdDetailStoryboard = sb;
        Helpers.Motion.BeginExact(sb);
    }

    private void ApplyNeutralOsdGradient()
    {
        OsdGradientStart.Color = Color.FromArgb(184, OsdNeutralBase.R, OsdNeutralBase.G, OsdNeutralBase.B);
        var mid = Color.FromArgb(86, OsdNeutralBase.R, OsdNeutralBase.G, OsdNeutralBase.B);
        OsdGradientMiddle.Color = mid;
        OsdGradientMirror.Color = mid;
    }

    /// <summary>Stops the timers and storyboards of the toast on screen and returns the new generation.</summary>
    private int CancelOsdAnimations()
    {
        _osdGeneration++;
        _osdHideTimer?.Stop();
        _osdSafetyTimer?.Stop();
        try
        {
            _osdShowStoryboard?.Stop();
            _osdHideStoryboard?.Stop();
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("OsdCancel", ex);
        }
        _osdShowStoryboard = null;
        _osdHideStoryboard = null;
        return _osdGeneration;
    }

    /// <summary>Takes the toast off screen right now (leaving the player, clip changes that reset the view).</summary>
    private void HideOsdNow()
    {
        CancelOsdAnimations();
        _osdDetailStoryboard?.Stop();
        _osdDetailStoryboard = null;
        _osdDetailShown = false;
        OsdToastContainer.Opacity = 0;
        OsdToastContainer.Visibility = Visibility.Collapsed;
        OsdDetailText.Visibility = Visibility.Collapsed;
        if (_osdDetailWrapper != null) _osdDetailWrapper.Visibility = Visibility.Collapsed;
    }

    private void StartOsdHideTimer(int durationMs, int generation)
    {
        _osdHideTimer?.Stop();
        _osdHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 400, 5000)) };
        _osdHideTimer.Tick += (s, e) =>
        {
            if (s is DispatcherTimer timer) timer.Stop();
            if (generation != _osdGeneration) return;

            _osdShowStoryboard?.Stop();
            _osdShowStoryboard = null;
            var prefs = Storage.CurrentSettings.Osd ?? new OsdPreferences();
            double exitShift = prefs.Position == OsdPosition.Bottom ? 6 : -6;
            var sbOut = new Storyboard();
            sbOut.Children.Add(Helpers.Motion.Spline(OsdToastContainer, "Opacity", 0, Helpers.Motion.Medium, from: OsdToastContainer.Opacity, accelerate: true));
            sbOut.Children.Add(Helpers.Motion.Spline(OsdContentTranslation, "Y", exitShift, Helpers.Motion.Medium, from: OsdContentTranslation.Y, accelerate: true));
            sbOut.Completed += (s2, e2) => FinishOsdHide(generation);
            _osdHideStoryboard = sbOut;

            // Completed can be skipped (the storyboard gets replaced, the app is busy), so a second timer
            // guarantees the toast is collapsed shortly after the fade ends
            _osdSafetyTimer?.Stop();
            _osdSafetyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Helpers.Motion.Medium + 300) };
            _osdSafetyTimer.Tick += (s3, e3) =>
            {
                if (s3 is DispatcherTimer safety) safety.Stop();
                FinishOsdHide(generation);
            };
            _osdSafetyTimer.Start();

            try
            {
                Helpers.Motion.BeginExact(sbOut);
            }
            catch (Exception ex)
            {
                Helpers.Log.Error("OsdHide", ex);
                FinishOsdHide(generation);
            }
        };
        _osdHideTimer.Start();
    }

    private void FinishOsdHide(int generation)
    {
        if (generation != _osdGeneration) return;
        _osdSafetyTimer?.Stop();
        try { _osdHideStoryboard?.Stop(); } catch { }
        _osdHideStoryboard = null;
        OsdToastContainer.Opacity = 0;
        OsdContentTranslation.Y = 0;
        OsdToastContainer.Visibility = Visibility.Collapsed;
    }

    /// <summary>Top (under the header), centre, or bottom (over the controls); the band follows.</summary>
    private void ApplyOsdLayout(OsdPreferences prefs)
    {
        if (_osdAppliedPosition == prefs.Position) return;
        _osdAppliedPosition = prefs.Position;
        switch (prefs.Position)
        {
            case OsdPosition.Center:
                OsdContent.VerticalAlignment = VerticalAlignment.Center;
                OsdContent.Margin = new Thickness(0);
                OsdGradient.VerticalAlignment = VerticalAlignment.Center;
                OsdGradient.Height = 300;
                // Symmetric band: clear, dark middle, clear
                SetOsdStops(endA: 0, mirror: 0.25, start: 0.5, middle: 0.75, endB: 1);
                break;
            case OsdPosition.Bottom:
                OsdContent.VerticalAlignment = VerticalAlignment.Bottom;
                OsdContent.Margin = new Thickness(0, 0, 0, BarClearance + 16);
                OsdGradient.VerticalAlignment = VerticalAlignment.Bottom;
                OsdGradient.Height = 280;
                SetOsdStops(endA: 0, mirror: 0.5, start: 1, middle: 0.5, endB: 0);
                break;
            default:
                OsdContent.VerticalAlignment = VerticalAlignment.Top;
                OsdContent.Margin = new Thickness(0, 58, 0, 0);
                OsdGradient.VerticalAlignment = VerticalAlignment.Top;
                OsdGradient.Height = 240;
                SetOsdStops(endA: 1, mirror: 0.5, start: 0, middle: 0.5, endB: 1);
                break;
        }
    }

    private void SetOsdStops(double endA, double mirror, double start, double middle, double endB)
    {
        OsdGradientEndA.Offset = endA;
        OsdGradientMirror.Offset = mirror;
        OsdGradientStart.Offset = start;
        OsdGradientMiddle.Offset = middle;
        OsdGradientEndB.Offset = endB;
    }

    /// <summary>A soft drop shadow under the OSD text (composition, from the text's own alpha mask).</summary>
    private void EnsureOsdShadow()
    {
        if (_osdShadowReady) return;
        _osdShadowReady = true;
        try
        {
            AttachTextShadow(OsdToastText, 14f, 0.75f);
            _osdDetailWrapper = AttachTextShadow(OsdDetailText, 8f, 0.7f);
            if (_osdDetailWrapper != null)
            {
                _osdDetailTranslate = new TranslateTransform();
                _osdDetailWrapper.RenderTransform = _osdDetailTranslate;
            }
        }
        catch (Exception ex)
        {
            Helpers.Log.Error("OsdShadow", ex);
        }
    }

    private static Grid? AttachTextShadow(TextBlock text, float blur, float opacity)
    {
        var host = new Microsoft.UI.Xaml.Shapes.Rectangle { IsHitTestVisible = false };
        if (text.Parent is not Panel panel) return null;

        // The shadow lives in a sibling sized to the text, behind it
        var wrapper = new Grid { HorizontalAlignment = text.HorizontalAlignment };
        int index = panel.Children.IndexOf(text);
        panel.Children.RemoveAt(index);
        wrapper.Children.Add(host);
        wrapper.Children.Add(text);
        panel.Children.Insert(index, wrapper);
        wrapper.Visibility = text.Visibility;
        text.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (s, dp) => wrapper.Visibility = text.Visibility);

        var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        var shadow = compositor.CreateDropShadow();
        shadow.BlurRadius = blur;
        shadow.Opacity = opacity;
        shadow.Color = Microsoft.UI.Colors.Black;
        shadow.Offset = new Vector3(0, 2, 0);
        shadow.Mask = text.GetAlphaMask();
        var sprite = compositor.CreateSpriteVisual();
        sprite.Shadow = shadow;
        var sizeBinding = compositor.CreateExpressionAnimation("host.Size");
        sizeBinding.SetReferenceParameter("host", ElementCompositionPreview.GetElementVisual(host));
        sprite.StartAnimation("Size", sizeBinding);
        ElementCompositionPreview.SetElementChildVisual(host, sprite);
        return wrapper;
    }
}
