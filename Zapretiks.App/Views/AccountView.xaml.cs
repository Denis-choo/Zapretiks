using System.Net.Mail;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;

namespace Zapretiks.App.Views;

public partial class AccountView : UserControl
{
    private enum Form { Login, Registration, Reset }
    private Form current;
    private readonly DispatcherTimer countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset retryAt;
    private string? lastRecipient;
    private Form lastPurpose;

    public AccountView()
    {
        InitializeComponent();
        SetFeedbackTarget(false);
        countdown.Tick += (_, _) => UpdateCountdown();
        Unloaded += (_, _) => countdown.Stop();
        Loaded += (_, _) => UpdateCountdown();
        NicknameInput.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && IsLoaded)
                Dispatcher.InvokeAsync(() =>
                {
                    if (!NicknameInput.IsVisible) return;
                    NicknameInput.Focus();
                    NicknameInput.SelectAll();
                }, DispatcherPriority.Input);
        };
    }

    private void PasswordPreviewChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && RevealPassword.IsPressed)
        {
            VisiblePassword.Text = PasswordInput.Password;
            PasswordPreview.ScrollToRightEnd();
        }
        else VisiblePassword.Text = string.Empty;
    }

    private void ProfileKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not AccountViewModel { IsEditing: true } profile) return;
        var command = e.Key switch
        {
            Key.Enter => profile.SaveProfileCommand,
            Key.Escape => profile.CancelEditCommand,
            _ => null
        };
        if (command is null) return;
        e.Handled = true;
        if (command.CanExecute(null)) command.Execute(null);
    }

    private void ShowLogin(object sender, RoutedEventArgs e) => ChangeForm(Form.Login);
    private void ShowRegistration(object sender, RoutedEventArgs e) => ChangeForm(Form.Registration);
    private void ShowReset(object sender, RoutedEventArgs e) => ChangeForm(Form.Reset);

    private void ChangeForm(Form form)
    {
        current = form;
        var signingIn = form == Form.Login;
        FormTitle.Text = form switch
        {
            Form.Registration => "Регистрация",
            Form.Reset => "Новый пароль",
            _ => "Вход"
        };
        SubmitButton.Content = form switch
        {
            Form.Registration => "Зарегистрироваться",
            Form.Reset => "Изменить пароль",
            _ => "Войти"
        };
        PasswordLabel.Content = form == Form.Reset ? "Новый пароль" : "Пароль";
        PasswordInput.Clear();
        CodeInput.Clear();
        RegistrationName.Visibility = form == Form.Registration ? Visibility.Visible : Visibility.Collapsed;
        CodeForm.Visibility = signingIn ? Visibility.Collapsed : Visibility.Visible;
        RegistrationLink.Visibility = ResetLink.Visibility = signingIn ? Visibility.Visible : Visibility.Collapsed;
        SignInLink.Visibility = signingIn ? Visibility.Collapsed : Visibility.Visible;
        if (DataContext is AccountViewModel { SignedIn: false } account) account.ClearMessage();
        SetFeedbackTarget(false);
        UpdateCountdown();
        if (signingIn && EmailInput.Text.Trim().Length > 0) PasswordInput.Focus();
        else EmailInput.Focus();
    }

    private void FieldChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is AccountViewModel { Busy: false, SignedIn: false } account)
            account.ClearMessage();
    }

    private void EmailChanged(object sender, TextChangedEventArgs e)
    {
        FieldChanged(sender, e);
        if (!IsInitialized) return;
        CodeInput.Clear();
        UpdateCountdown();
    }

    private void SetFeedbackTarget(bool nearCode)
    {
        var visible = nearCode ? CodeFeedback : FormFeedback;
        var hidden = nearCode ? FormFeedback : CodeFeedback;
        visible.ClearValue(VisibilityProperty);
        hidden.Visibility = Visibility.Collapsed;
    }

    private bool ValidateEmail(AccountViewModel account)
    {
        var email = EmailInput.Text.Trim();
        if (MailAddress.TryCreate(email, out var address) && address.Address == email && address.Host.Contains('.'))
            return true;
        account.ShowError("Проверьте адрес электронной почты.");
        EmailInput.Focus();
        return false;
    }

    private void UpdateCountdown()
    {
        var sameRequest = current == lastPurpose && string.Equals(EmailInput.Text.Trim(), lastRecipient, StringComparison.OrdinalIgnoreCase);
        var seconds = sameRequest ? (int)Math.Ceiling((retryAt - DateTimeOffset.UtcNow).TotalSeconds) : 0;
        RequestCodeButton.IsEnabled = seconds <= 0;
        RequestCodeButton.Content = seconds > 0 ? $"Повтор через {seconds} с" : "Получить код";
        countdown.IsEnabled = seconds > 0 && IsLoaded;
    }

    private async void RequestCode(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountViewModel { Busy: false } account) return;
        SetFeedbackTarget(true);
        if (!ValidateEmail(account)) return;
        RequestCodeButton.Content = "Отправляем…";
        var sent = await account.SendCodeAsync(EmailInput.Text, current == Form.Reset);
        if (sent || account.RetryAfter.HasValue)
        {
            retryAt = DateTimeOffset.UtcNow + (account.RetryAfter ?? TimeSpan.FromMinutes(1));
            lastRecipient = EmailInput.Text.Trim();
            lastPurpose = current;
            CodeInput.Focus();
        }
        UpdateCountdown();
        if (account.EmailAlreadyRegistered)
            ExistingAccount.BringIntoView();
        else
            CodeFeedback.BringIntoView();
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountViewModel { Busy: false } account) return;
        SetFeedbackTarget(current != Form.Login);
        if (!ValidateEmail(account)) return;
        if (current != Form.Login && (CodeInput.Text.Length != 6 || !CodeInput.Text.All(char.IsAsciiDigit)))
        {
            account.ShowError("Введите 6 цифр из письма.");
            CodeInput.Focus();
            return;
        }
        SetFeedbackTarget(false);
        if (current == Form.Registration && NameInput.Text.Trim().Length < 2)
        {
            account.ShowError("Введите ник от двух символов.");
            NameInput.Focus();
            return;
        }
        var password = PasswordInput.Password;
        if (!AccountPasswordPolicy.Accepts(password))
        {
            account.ShowError(password.Length == 0 ? "Введите пароль." : AccountPasswordPolicy.Error);
            PasswordInput.Focus();
            return;
        }
        var originalText = SubmitButton.Content;
        SubmitButton.Content = current == Form.Login ? "Входим…" : "Проверяем…";
        var succeeded = current switch
        {
            Form.Registration => await account.RegisterAsync(EmailInput.Text, CodeInput.Text, password, NameInput.Text),
            Form.Reset => await account.ResetPasswordAsync(EmailInput.Text, CodeInput.Text, password),
            _ => await account.SignInAsync(EmailInput.Text, password)
        };
        SubmitButton.Content = originalText;
        if (!succeeded && !account.SignedIn)
        {
            if (current == Form.Login)
            {
                PasswordInput.Focus();
                PasswordInput.SelectAll();
            }
            if (account.EmailAlreadyRegistered)
                ExistingAccount.BringIntoView();
            else
                FormFeedback.BringIntoView();
            return;
        }
        ChangeForm(Form.Login);
        if (account.SignedIn)
        {
            NameInput.Clear();
            return;
        }
        account.ConfirmPasswordReset();
        PasswordInput.Focus();
    }
}
