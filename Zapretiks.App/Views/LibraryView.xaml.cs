using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Zapretiks.App.Views;

public partial class LibraryView : UserControl
{
    public LibraryView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => ResetRemoval();
    }

    private void OnProfileSelected(object sender, SelectionChangedEventArgs e)
    {
        ResetRemoval();
        DetailScroll?.ScrollToTop();
    }

    private void AskToRemove(object sender, RoutedEventArgs e)
    {
        FileActions.Visibility = Visibility.Collapsed;
        RemoveConfirmation.Visibility = Visibility.Visible;
        CancelRemoval.Focus();
        RemoveConfirmation.BringIntoView();
    }

    private void CancelRemove(object sender, RoutedEventArgs e) => ResetRemoval();

    private void ResetRemoval()
    {
        if (RemoveConfirmation is null) return;
        RemoveConfirmation.Visibility = Visibility.Collapsed;
        FileActions.Visibility = Visibility.Visible;
    }

    private void OnEditorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ResetRemoval();
        if (e.NewValue is false && e.OldValue is true && IsVisible)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                DetailScroll.ScrollToTop();
                ProfilesList.Focus();
                if (ProfilesList.SelectedItem is { } selected)
                    ProfilesList.ScrollIntoView(selected);
            });
    }
}
