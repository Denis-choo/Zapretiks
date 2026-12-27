using System.Windows;
using System.Windows.Input;

namespace Zapretiks.App.Views;

internal sealed record DialogRequest(string Title, string Message, string? Action = null, string? Details = null);

internal partial class ActionDialog : Window
{
    internal ActionDialog(DialogRequest request)
    {
        InitializeComponent();
        Title = request.Title;
        Message.Text = request.Message;
        AcceptAction.Content = request.Action ?? "Закрыть";
        if (request.Action is null)
        {
            CancelAction.Visibility = Visibility.Collapsed;
            AcceptAction.SetResourceReference(StyleProperty, "PrimaryButton");
        }
        if (!string.IsNullOrWhiteSpace(request.Details))
        {
            Details.Text = request.Details;
            DetailPanel.Visibility = Visibility.Visible;
        }
    }

    internal static bool Present(DialogRequest request)
    {
        var owner = Application.Current?.MainWindow as MainWindow;
        if (owner is not { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            // Only startup errors are allowed before the shell is visible.
            if (request.Action is null) new ActionDialog(request).ShowDialog();
            return false;
        }

        var dialog = new ActionDialog(request)
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        Motion.SetReveal(owner.DialogShade, true);
        try { return dialog.ShowDialog() == true; }
        finally { Motion.SetReveal(owner.DialogShade, false); }
    }

    private void Appear(object sender, RoutedEventArgs e)
    {
        Motion.SetFade(Surface, 1);
        Keyboard.Focus(CancelAction.IsVisible ? CancelAction : AcceptAction);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
