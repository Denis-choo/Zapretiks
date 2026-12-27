using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Zapretiks.App.Views;

public partial class ProfileEditorView : UserControl
{
    public ProfileEditorView() => InitializeComponent();

    private void OnSectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Sections && Sections.Template?.FindName("PageScroll", Sections) is ScrollViewer page)
            page.ScrollToTop();
    }

    private void OnEditorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (IsVisible)
                {
                    Sections.SelectedIndex = 0;
                    EditorScroll.ScrollToTop();
                    NameField.Focus();
                }
            });
    }
}
