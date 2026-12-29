using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace Reeled.Views;

/// <summary>
/// The card size slider. Cards always fill the row, so their size changes in whole columns; the cards glide
/// and grow from where they were instead of jumping. Only this does it: gliding on every layout change made
/// window resizes and the sidebar trail behind.
/// </summary>
public sealed partial class HomePage
{
    // What the running glide started from, to pick up from there when the next column change comes mid-way
    private readonly Dictionary<UIElement, (Vector2 Offset, float Scale)> _cardGlides = new();
    private long _cardGlideStart;

    private void ResizeCardsAnimated()
    {
        if (ClipsGridView == null) return;
        double available = GetClipsAvailableWidth(-1);
        // Same number of columns means the same cards: nothing to lay out again
        if (_lastCalculatedWidth > 0 && available > 50 && CalculateResponsiveColumns(available, -1) == _lastColumnCount) return;

        bool animate = !Helpers.Motion.IsReduced && !IsListMode && ClipsGridView.IsLoaded && ClipsGridView.ActualHeight > 0 &&
                       ClipsGridView.Visibility == Visibility.Visible && !ViewModel.ShowSkeletonLoading && _lastCalculatedWidth > 0;
        var before = animate ? CardBounds() : null;

        _lastCalculatedWidth = -1;
        _lastColumnCount = -1;
        UpdateGridResponsiveLayout();
        if (before == null || before.Count == 0) return;

        ClipsGridView.UpdateLayout();
        GlideCards(before);
    }

    /// <summary>Where the cards and date headers are on screen now, a glide in flight included.</summary>
    private Dictionary<UIElement, Rect> CardBounds()
    {
        double t = Stopwatch.GetElapsedTime(_cardGlideStart).TotalMilliseconds / Helpers.Motion.Medium;
        float left = t >= 1 ? 0 : (float)(1 - Helpers.Motion.DecelerateAt(t));
        var result = new Dictionary<UIElement, Rect>();
        foreach (var (element, rect) in LaidOutCards())
        {
            if (left > 0 && _cardGlides.TryGetValue(element, out var glide))
            {
                double scale = 1 + (glide.Scale - 1) * left;
                result[element] = new Rect(rect.X + glide.Offset.X * left, rect.Y + glide.Offset.Y * left, rect.Width * scale, rect.Height * scale);
            }
            else
            {
                result[element] = rect;
            }
        }
        return result;
    }

    private IEnumerable<(FrameworkElement Element, Rect Bounds)> LaidOutCards()
    {
        double height = ClipsGridView.ActualHeight;
        foreach (var panel in _activeGroupWrapGrids)
        {
            if (panel.XamlRoot == null) continue;
            foreach (var child in panel.Children)
            {
                if (child is not (GridViewItem or ListViewBaseHeaderItem) || child is not FrameworkElement { ActualWidth: > 0 } element) continue;
                Rect bounds;
                try
                {
                    bounds = element.TransformToVisual(ClipsGridView).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
                }
                catch (Exception)
                {
                    continue; // not in the grid any more
                }
                // Cards kept ready off screen: only the ones just outside can come into view
                if (bounds.Bottom < -height || bounds.Top > height * 2) continue;
                yield return (element, bounds);
            }
        }
    }

    private void GlideCards(Dictionary<UIElement, Rect> before)
    {
        _cardGlides.Clear();
        _cardGlideStart = Stopwatch.GetTimestamp();
        var duration = TimeSpan.FromMilliseconds(Helpers.Motion.Medium);
        foreach (var (element, now) in LaidOutCards())
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = Helpers.Motion.DecelerateCurve(compositor);

            if (!before.TryGetValue(element, out var old))
            {
                // New on screen: nowhere to come from, so it fades in
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, 0f);
                fade.InsertKeyFrame(1f, 1f, ease);
                fade.Duration = duration;
                visual.StartAnimation("Opacity", fade);
                continue;
            }

            var offset = new Vector2((float)(old.X - now.X), (float)(old.Y - now.Y));
            float scale = element is GridViewItem ? (float)(old.Width / now.Width) : 1f;
            _cardGlides[element] = (offset, scale);

            var move = compositor.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(0f, new Vector3(offset, 0));
            move.InsertKeyFrame(1f, Vector3.Zero, ease);
            move.Duration = duration;
            visual.StartAnimation("Translation", move);

            var grow = compositor.CreateVector3KeyFrameAnimation();
            grow.InsertKeyFrame(0f, new Vector3(scale, scale, 1));
            grow.InsertKeyFrame(1f, Vector3.One, ease);
            grow.Duration = duration;
            visual.StartAnimation("Scale", grow);
        }
    }
}
