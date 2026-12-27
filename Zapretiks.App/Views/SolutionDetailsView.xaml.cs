using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Zapretiks.App.ViewModels;

namespace Zapretiks.App.Views;

public partial class SolutionDetailsView : UserControl
{
    private FrameworkElement? opener;

    public SolutionDetailsView() => InitializeComponent();

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsVisible)
        {
            opener = Keyboard.FocusedElement as FrameworkElement;
            Changes.IsExpanded = false;
            ActionsScroll.ScrollToTop();
            DetailScroll.ScrollToTop();
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || !IsHitTestVisible) return;
                if (DataContext is CatalogViewModel { ShowDiscussionOnOpen: true, CanComment: true })
                {
                    CommentBox.BringIntoView();
                    CommentBox.Focus();
                }
                else CloseDetails.Focus();
            }, DispatcherPriority.Input);
        }
        else
        {
            if (opener is { IsVisible: true, IsEnabled: true } &&
                Window.GetWindow(this) is { IsVisible: true, DataContext: ShellViewModel { CurrentPage: CatalogViewModel } })
                opener.Focus();
            opener = null;
        }
    }

    private void FitCover(object sender, SizeChangedEventArgs e)
    {
        // Keep room for the reactions and install controls in a short window.
        SolutionCover.MaxHeight = Math.Max(78, e.NewSize.Height - 184);
    }

    private void GoToComments(object sender, RoutedEventArgs e)
    {
        // Align the section heading even when a long thread extends beyond the viewport.
        var top = Comments.TranslatePoint(new Point(), DetailScroll).Y;
        DetailScroll.ScrollToVerticalOffset(DetailScroll.VerticalOffset + top);
        if (DataContext is CatalogViewModel { CanComment: true }) CommentBox.Focus();
    }

    private void FocusComment(object sender, RoutedEventArgs e)
    {
        // The reply banner becomes visible after the command has run.
        Dispatcher.InvokeAsync(() =>
        {
            if (!IsVisible || !CommentBox.IsVisible) return;
            DetailScroll.ScrollToVerticalOffset(DetailScroll.VerticalOffset + Comments.TranslatePoint(new Point(), DetailScroll).Y);
            CommentBox.Focus();
        }, DispatcherPriority.Input);
    }

    private void DismissDetails(object sender, RoutedEventArgs e)
    {
        if (DataContext is CatalogViewModel catalog) catalog.IsDetailOpen = false;
        e.Handled = true;
    }

    private void OnDetailsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DismissDetails(sender, e);
        if (e.Handled || e.OriginalSource is TextBox || Keyboard.Modifiers != ModifierKeys.None) return;
        var scroll = ActionsScroll.IsKeyboardFocusWithin ? ActionsScroll : DetailScroll;
        if (e.Key == Key.PageDown) scroll.PageDown();
        else if (e.Key == Key.PageUp) scroll.PageUp();
        else return;
        e.Handled = true;
    }
}
