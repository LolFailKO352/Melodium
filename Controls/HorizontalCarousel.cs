using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace Melodium.Controls;

/// <summary>
/// Horizontální oříznutý karusel bez vnitřního ScrollVieweru.
/// Nikdy neodchytává kolečko myši (PointerWheelChanged volně probublává do nadřazeného ScrollVieweru stránky)
/// a posouvá obsah plynule výhradně přes metody SlideBy / SlideTo (tlačítka šipek &lt; a &gt;).
/// </summary>
public sealed class HorizontalCarousel : Panel
{
    private double _offset;
    private double _viewportWidth;
    private double _contentWidth;
    private Storyboard? _slideStoryboard;
    private double _lastNotifiedViewport = -1;
    private double _lastNotifiedContent = -1;
    private double _lastNotifiedOffset = -1;

    public double HorizontalOffset => _offset;
    public double ViewportWidth => _viewportWidth;
    public double ContentWidth => _contentWidth;
    public double ScrollableWidth => Math.Max(0, _contentWidth - _viewportWidth);
    public bool HasOverflow => ScrollableWidth > 1.0;
    public bool CanScrollPrev => _offset > 1.0;
    public bool CanScrollNext => _offset < (ScrollableWidth - 1.0);

    public event EventHandler? MetricsChanged;

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxHeight = 0;
        double maxContentWidth = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            maxContentWidth = Math.Max(maxContentWidth, child.DesiredSize.Width);
            maxHeight = Math.Max(maxHeight, child.DesiredSize.Height);
        }

        double desiredWidth = double.IsInfinity(availableSize.Width)
            ? maxContentWidth
            : availableSize.Width;

        return new Size(desiredWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _viewportWidth = finalSize.Width;
        double maxContentWidth = 0;

        foreach (var child in Children)
        {
            double childWidth = Math.Max(finalSize.Width, child.DesiredSize.Width);
            maxContentWidth = Math.Max(maxContentWidth, child.DesiredSize.Width);

            if (child.RenderTransform is not TranslateTransform)
            {
                child.RenderTransform = new TranslateTransform { X = -_offset };
            }

            child.Arrange(new Rect(0, 0, childWidth, finalSize.Height));
        }

        _contentWidth = maxContentWidth;
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, finalSize.Width), Math.Max(0, finalSize.Height)) };

        double clamped = Math.Clamp(_offset, 0, ScrollableWidth);
        if (Math.Abs(clamped - _offset) > 0.5)
        {
            _offset = clamped;
            StopAnimationAndSnap();
        }

        NotifyMetricsIfChanged();
        return finalSize;
    }

    public void SlideBy(double delta, int durationMs = 260)
    {
        SlideTo(_offset + delta, durationMs);
    }

    public void SlideTo(double targetOffset, int durationMs = 260)
    {
        double clamped = Math.Clamp(targetOffset, 0, ScrollableWidth);
        if (Math.Abs(clamped - _offset) < 0.5 && _slideStoryboard == null)
        {
            NotifyMetricsIfChanged(force: true);
            return;
        }

        _offset = clamped;
        double targetX = -_offset;

        _slideStoryboard?.Stop();
        _slideStoryboard = null;

        if (Children.Count == 0)
        {
            NotifyMetricsIfChanged(force: true);
            return;
        }

        var sb = new Storyboard();
        bool hasAnim = false;

        foreach (var child in Children)
        {
            if (child.RenderTransform is not TranslateTransform transform)
            {
                transform = new TranslateTransform { X = 0 };
                child.RenderTransform = transform;
            }

            if (durationMs <= 0)
            {
                transform.X = targetX;
            }
            else
            {
                var anim = new DoubleAnimation
                {
                    From = transform.X,
                    To = targetX,
                    Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(anim, transform);
                Storyboard.SetTargetProperty(anim, "X");
                sb.Children.Add(anim);
                hasAnim = true;
            }
        }

        if (hasAnim)
        {
            _slideStoryboard = sb;
            sb.Completed += (s, e) =>
            {
                if (_slideStoryboard == sb)
                {
                    _slideStoryboard = null;
                }
            };
            sb.Begin();
        }

        NotifyMetricsIfChanged(force: true);
    }

    public void ResetOffset()
    {
        _offset = 0;
        StopAnimationAndSnap();
        NotifyMetricsIfChanged(force: true);
    }

    private void StopAnimationAndSnap()
    {
        _slideStoryboard?.Stop();
        _slideStoryboard = null;
        foreach (var child in Children)
        {
            if (child.RenderTransform is TranslateTransform t)
            {
                t.X = -_offset;
            }
        }
    }

    private void NotifyMetricsIfChanged(bool force = false)
    {
        if (!force &&
            Math.Abs(_viewportWidth - _lastNotifiedViewport) < 0.5 &&
            Math.Abs(_contentWidth - _lastNotifiedContent) < 0.5 &&
            Math.Abs(_offset - _lastNotifiedOffset) < 0.5)
        {
            return;
        }

        _lastNotifiedViewport = _viewportWidth;
        _lastNotifiedContent = _contentWidth;
        _lastNotifiedOffset = _offset;

        if (DispatcherQueue != null)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                MetricsChanged?.Invoke(this, EventArgs.Empty);
            });
        }
        else
        {
            MetricsChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

