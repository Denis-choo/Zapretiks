using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Zapretiks.App.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        SizeChanged += FitOverview;
        RuntimeArea.SizeChanged += (_, _) => FitPreview();
    }

    private void FitOverview(object sender, SizeChangedEventArgs args)
    {
        // Use the viewport, never the scroll extent. Opening the ports editor
        // must not change the scale or make the controls jump under the cursor.
        var size = args.NewSize;
        var growth = Math.Clamp(Math.Min((size.Width - 760) / 560, (size.Height - 585) / 200), 0, 1.35);
        RuntimeArea.MaxWidth = Math.Round(838 + 270 * growth);
        DialScale.ScaleX = DialScale.ScaleY = Math.Round(1 + .34 * growth, 2);
        ControlsScale.ScaleX = ControlsScale.ScaleY = Math.Round(1 + .12 * growth, 2);
        var shortWindow = size.Height < 575;
        Overview.Margin = shortWindow ? new Thickness(28, 8, 28, 10) : new Thickness(40, 24, 40, 30);
        RuntimeArea.Margin = shortWindow ? new Thickness(0, 5, 0, 8) : new Thickness(0, 14, 0, 20);
        PreviewHeading.Margin = new Thickness(0, 0, 0, shortWindow ? 7 : 16);
        FitPreview();
    }

    private void FitPreview()
    {
        // Give the controls priority. A short strip can still show the cover, title
        // and date side by side before the page needs to scroll.
        var remaining = Math.Floor(ActualHeight - Overview.Margin.Top - Overview.Margin.Bottom
            - Heading.DesiredSize.Height - RuntimeArea.DesiredSize.Height - PreviewHeading.DesiredSize.Height);
        var compact = remaining < 150;
        PreviewCards.Tag = compact ? "Compact" : null;
        PreviewCards.Height = compact ? Math.Clamp(remaining, 76, 100)
            : Math.Min(remaining, Math.Clamp(Math.Round(ActualHeight * .27), 160, 240));
    }

    // The centred block changes height when controls appear after a start or a switch.
    private void OnRuntimePanelSizeChanged(object sender, SizeChangedEventArgs args)
    {
        FitPreview();
        if (!args.HeightChanged || args.PreviousSize.Height == 0 || !IsLoaded ||
            !SystemParameters.ClientAreaAnimation) return;

        var panel = (StackPanel)sender;
        if (panel.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
            panel.RenderTransform = offset = new TranslateTransform();
        double delta = (args.NewSize.Height - args.PreviousSize.Height) / 2;
        offset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(Math.Clamp(offset.Y + delta, -32, 32), 0, TimeSpan.FromMilliseconds(225))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }
}

public sealed class FeaturedCardPanel : UniformGrid
{
    protected override Size MeasureOverride(Size constraint)
    {
        // Keep the overview to one row, even when the feed refreshes mid-resize.
        var cardWidth = constraint.Height < 150 ? 326 : 280;
        var capacity = Math.Clamp((int)(constraint.Width / cardWidth), 2, 4);
        Columns = Math.Min(capacity, Math.Max(InternalChildren.Count, 2));
        for (int i = 0; i < InternalChildren.Count; i++)
            InternalChildren[i].Visibility = i < Columns ? Visibility.Visible : Visibility.Collapsed;
        return base.MeasureOverride(constraint);
    }
}
