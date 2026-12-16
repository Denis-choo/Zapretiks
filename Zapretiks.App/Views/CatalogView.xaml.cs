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
    private Button? detailOpener;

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

    private void ToggleFilters(object sender, RoutedEventArgs e) =>
        Filters.Visibility = Filters.IsVisible ? Visibility.Collapsed : Visibility.Visible;

    private void CanFocusSearch(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = IsEnabled && IsHitTestVisible && Store.IsEnabled;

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
        if (sender is not Button { DataContext: ProfileRow row } opener || DataContext is not CatalogViewModel catalog)
            return;

        detailOpener = opener;
        catalog.OpenDetails(row);
    }

    private void DismissDetails(object sender, RoutedEventArgs e)
    {
        if (DataContext is CatalogViewModel catalog) catalog.IsDetailOpen = false;
        e.Handled = true;
    }

    private void OnCatalogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DetailLayer.IsVisible) DismissDetails(sender, e);
    }

    private void DetailVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DetailLayer.IsVisible)
        {
            DetailScroll.ScrollToTop();
            CloseDetails.Focus();
        }
        else if (IsVisible)
        {
            if (detailOpener?.Focus() != true) SearchField.Focus();
            detailOpener = null;
        }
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
        Columns = width >= 690 ? Math.Max(3, (int)(width / 286)) : Math.Max(1, (int)(width / 230));
        CoverHeight = Math.Clamp(Math.Round((width / Columns - 18) / 2), 110, 168);
        return base.MeasureOverride(availableSize);
    }
}
