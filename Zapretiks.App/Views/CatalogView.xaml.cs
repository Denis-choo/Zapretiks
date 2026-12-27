using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Zapretiks.App.ViewModels;

namespace Zapretiks.App.Views;

public partial class CatalogView : UserControl
{
    private readonly KeyBinding findShortcut;
    private Window? shortcutOwner;

    public CatalogView()
    {
        InitializeComponent();
        findShortcut = new KeyBinding(ApplicationCommands.Find, Key.F, ModifierKeys.Control) { CommandTarget = this };
        Loaded += (_, _) =>
        {
            shortcutOwner = Window.GetWindow(this);
            shortcutOwner?.InputBindings.Add(findShortcut);
        };
        Unloaded += (_, _) =>
        {
            shortcutOwner?.InputBindings.Remove(findShortcut);
            shortcutOwner = null;
        };
    }

    private void OnFiltersReset(object sender, RoutedEventArgs e)
    {
        Filters.Visibility = Visibility.Collapsed;
        SearchField.Focus();
    }

    private void ToggleFilters(object sender, RoutedEventArgs e)
    {
        Filters.Visibility = Filters.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (Filters.Visibility == Visibility.Visible && SystemParameters.ClientAreaAnimation)
            Filters.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Filters.IsVisible && e.OriginalSource is not ComboBox { IsDropDownOpen: true })
        {
            Filters.Visibility = Visibility.Collapsed;
            FilterButton.Focus();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void CanFocusSearch(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = IsEnabled && IsHitTestVisible && Store.IsHitTestVisible;

    private void FocusSearch(object sender, ExecutedRoutedEventArgs e)
    {
        SearchField.Focus();
        SearchField.SelectAll();
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        SearchField.SetCurrentValue(TextBox.TextProperty, string.Empty);
        SearchField.Focus();
    }

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileRow row } || DataContext is not CatalogViewModel catalog)
            return;

        catalog.OpenDetails(row);
    }
}

public sealed class CatalogCardPanel : UniformGrid
{
    public static readonly DependencyProperty CoverHeightProperty = DependencyProperty.Register(
        nameof(CoverHeight), typeof(double), typeof(CatalogCardPanel), new PropertyMetadata(135d));

    public double CoverHeight
    {
        get => (double)GetValue(CoverHeightProperty);
        private set => SetValue(CoverHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 300;
        var capacity = Math.Max(1, (int)(width / 244));
        // Fill a short row without stretching a single search hit across the window.
        var minimum = Math.Max(1, (int)Math.Ceiling(width / 400));
        Columns = Math.Min(capacity, Math.Max(minimum, InternalChildren.Count));
        CoverHeight = Math.Clamp(Math.Round((width / Columns - 18) * 0.5 + 32), 146, 225);
        return base.MeasureOverride(availableSize);
    }
}
