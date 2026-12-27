using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Zapretiks.App;

/// <summary>One sliding selection for the entire rail. Its tail trails the leading edge.</summary>
public sealed class NavigationDrop : FrameworkElement
{
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(NavigationDrop),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender,
            (owner, _) => ((NavigationDrop)owner).Position()));

    public static readonly DependencyProperty FillProperty =
        DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(NavigationDrop),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    private readonly TranslateTransform offset = new();
    private double target = double.NaN;
    private double start, stretch, initialStretch, squash, initialSquash;

    public NavigationDrop() => RenderTransform = offset;

    internal void MoveTo(double center, bool animate)
    {
        if (center == target) return;
        // A second click mid-flight continues from the currently drawn shape.
        start = offset.Y + Height / 2;
        initialStretch = stretch;
        initialSquash = squash;
        var distance = Math.Abs(center - start);
        var move = animate && SystemParameters.ClientAreaAnimation && double.IsFinite(target) && distance > 1;
        target = center;
        BeginAnimation(ProgressProperty, move
            ? new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(315 + Math.Min(distance * .24, 98)))
                { FillBehavior = FillBehavior.Stop }
            : null);
        Position();
        InvalidateVisual();
    }

    private void Position()
    {
        var t = (double)GetValue(ProgressProperty);
        var travel = Math.Min(1, t / .84);
        var ease = travel * travel * (3 - 2 * travel);
        offset.Y = start + (target - start) * ease - Height / 2;
        var pulse = Math.Pow(Math.Sin(Math.PI * travel), 2);
        var settle = Math.Max(0, (t - .68) / .32);
        var blend = Math.Max(0, 1 - t * 5);
        stretch = initialStretch * blend + Math.Sign(target - start) * pulse;
        squash = initialSquash * blend + Math.Pow(Math.Sin(Math.PI * settle), 2);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!double.IsFinite(target)) return;
        var amount = Math.Abs(stretch);
        var radius = 23 - 8 * amount + 1.3 * squash;
        var front = 26 + 4 * amount - 1.6 * squash;
        var tail = 26 + 17 * amount - 2 * squash;
        var neck = radius * (1 - .78 * amount);
        var bend = radius * .552285;
        Point P(double x, double y) => new(ActualWidth / 2 + x, Height / 2 + (stretch < 0 ? -y : y));

        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(P(0, -tail), true, true);
            path.BezierTo(P(neck * .552285, -tail), P(radius, -tail + neck * .45), P(radius, -3 + 13 * amount), true, true);
            path.LineTo(P(radius, front - radius), true, true);
            path.BezierTo(P(radius, front - radius + bend), P(bend, front), P(0, front), true, true);
            path.BezierTo(P(-bend, front), P(-radius, front - radius + bend), P(-radius, front - radius), true, true);
            path.LineTo(P(-radius, -3 + 13 * amount), true, true);
            path.BezierTo(P(-radius, -tail + neck * .45), P(-neck * .552285, -tail), P(0, -tail), true, true);
        }
        shape.Freeze();
        dc.DrawGeometry(Fill, null, shape);
    }
}
