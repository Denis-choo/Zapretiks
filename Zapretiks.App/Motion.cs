using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Zapretiks.App;

// Template parts opt into one transform each. Never animate the hit target or its layout.
public static class Motion
{
    public static readonly DependencyProperty ScaleProperty = DependencyProperty.RegisterAttached(
        "Scale", typeof(double), typeof(Motion), new PropertyMetadata(1d, ScaleChanged));
    public static readonly DependencyProperty LiftProperty = DependencyProperty.RegisterAttached(
        "Lift", typeof(double), typeof(Motion), new PropertyMetadata(0d, LiftChanged));
    public static readonly DependencyProperty FadeProperty = DependencyProperty.RegisterAttached(
        "Fade", typeof(double), typeof(Motion), new PropertyMetadata(0d, FadeChanged));
    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(Motion), new PropertyMetadata(false, RevealChanged));
    public static readonly DependencyProperty SlideInProperty = DependencyProperty.RegisterAttached(
        "SlideIn", typeof(bool), typeof(Motion), new PropertyMetadata(false, SlideInChanged));

    public static void SetScale(DependencyObject target, double value) => target.SetValue(ScaleProperty, value);
    public static double GetScale(DependencyObject target) => (double)target.GetValue(ScaleProperty);
    public static void SetLift(DependencyObject target, double value) => target.SetValue(LiftProperty, value);
    public static double GetLift(DependencyObject target) => (double)target.GetValue(LiftProperty);
    public static void SetFade(DependencyObject target, double value) => target.SetValue(FadeProperty, value);
    public static double GetFade(DependencyObject target) => (double)target.GetValue(FadeProperty);
    public static void SetReveal(DependencyObject target, bool value) => target.SetValue(RevealProperty, value);
    public static bool GetReveal(DependencyObject target) => (bool)target.GetValue(RevealProperty);
    public static void SetSlideIn(DependencyObject target, bool value) => target.SetValue(SlideInProperty, value);
    public static bool GetSlideIn(DependencyObject target) => (bool)target.GetValue(SlideInProperty);

    private static void SlideInChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)target;
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
            element.RenderTransform = offset = new TranslateTransform(32, 0);
        bool show = (bool)args.NewValue;
        AnimateTransform(element, offset, TranslateTransform.XProperty, show ? 0 : 32, show ? 240 : 145);
    }

    private static void RevealChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var layer = (FrameworkElement)target;
        bool show = (bool)args.NewValue;
        var start = layer.Visibility == Visibility.Visible ? layer.Opacity : 0;
        var animation = Transition(layer, start, show ? 1 : 0, show ? 190 : 130);
        layer.IsHitTestVisible = show;
        if (show) layer.Visibility = Visibility.Visible;
        else if (animation == null) layer.Visibility = Visibility.Collapsed;
        else animation.Completed += (_, _) =>
        {
            if (!GetReveal(layer)) layer.Visibility = Visibility.Collapsed;
        };
        layer.Opacity = show ? 1 : 0;
        layer.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    private static void ScaleChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)target;
        if (element.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
            element.RenderTransform = scale = new ScaleTransform();
        double value = (double)args.NewValue;
        int duration = value < 1 ? 85 : 195;
        AnimateTransform(element, scale, ScaleTransform.ScaleXProperty, value, duration);
        AnimateTransform(element, scale, ScaleTransform.ScaleYProperty, value, duration);
    }

    private static void LiftChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)target;
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
            element.RenderTransform = offset = new TranslateTransform();
        AnimateTransform(element, offset, TranslateTransform.YProperty, -(double)args.NewValue, 190);
    }

    private static void AnimateTransform(FrameworkElement element, Transform transform,
        DependencyProperty property, double value, int duration)
    {
        var animation = Transition(element, (double)transform.GetValue(property), value, duration);
        transform.SetValue(property, value);
        transform.BeginAnimation(property, animation);
    }

    private static void FadeChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var element = (FrameworkElement)target;
        double value = (double)args.NewValue;
        var animation = Transition(element, element.Opacity, value, 180);
        element.Opacity = value;
        element.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    // Sample the current value so a quick reversal continues from the visible frame.
    private static DoubleAnimation? Transition(FrameworkElement element, double from, double to, int milliseconds) =>
        !element.IsLoaded || !SystemParameters.ClientAreaAnimation || from == to ? null :
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
}
