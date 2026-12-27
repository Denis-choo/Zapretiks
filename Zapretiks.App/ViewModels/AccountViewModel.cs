using System.IO;
using System.Net.Http;
using System.Windows.Input;
using System.Windows.Media;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal sealed class AccountViewModel : ViewModel
{
    private readonly CommunityCatalogClient? client;
    private readonly Action accountChanged;
    private readonly Action<CatalogOwnPublication> editPublication;
    private string? avatar;
    private string nickname = "";
    private string message = "";
    private bool hasError;
    private bool emailAlreadyRegistered;
    private bool busy;
    private IReadOnlyList<AccountPublicationRow> publications = [];

    public AccountViewModel(Session session, CommunityCatalogClient? client, Action accountChanged,
        Action<CatalogOwnPublication> editPublication)
    {
        this.client = client;
        this.accountChanged = accountChanged;
        this.editPublication = editPublication;
        LoadProfile();
        if (client is not null)
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            client.SessionExpired += () => dispatcher.InvokeAsync(() =>
            {
                if (!SignedIn) ReloadAccount();
            });
        }
        RefreshCommand = session.Command(() => RunAsync(LoadAsync), () => SignedIn && !Busy);
        LogOutCommand = session.Command(() => RunAsync(async () =>
        {
            try { await client!.LogOutAsync(); }
            finally { ReloadAccount(); }
        }), () => SignedIn && !Busy);
        BeginEditCommand = session.Command(() =>
        {
            ClearMessage();
            IsEditing = true;
            return Task.CompletedTask;
        }, () => SignedIn && !Busy && !IsEditing);
        CancelEditCommand = session.Command(() =>
        {
            ClearMessage();
            LoadProfile();
            return Task.CompletedTask;
        }, () => SignedIn && !Busy && IsEditing);
        SaveProfileCommand = session.Command(() => RunAsync(async () =>
        {
            await client!.UpdateProfileAsync(new(Nickname, avatar));
            LoadProfile();
            accountChanged();
            Message = "Профиль обновлён.";
        }), () => SignedIn && !Busy && HasChanges && !string.IsNullOrWhiteSpace(Nickname));
        ChooseAvatarCommand = session.Command(() => RunAsync(async () =>
        {
            if (session.Dialogs.ChooseCover("Выберите аватар") is { } path)
            {
                var picture = await SolutionCover.ReadFileAsync(path, 192, 64 * 1024);
                IsEditing = true;
                SetAvatar(picture);
            }
        }), () => SignedIn && !Busy);
        RemoveAvatarCommand = session.Command(_ =>
        {
            ClearMessage();
            IsEditing = true;
            SetAvatar(null);
            return Task.CompletedTask;
        }, _ => SignedIn && !Busy && avatar is not null);
        EditPublicationCommand = session.Command(parameter =>
        {
            if (parameter is AccountPublicationRow row && row.CanEdit)
                this.editPublication(row.Publication);
            return Task.CompletedTask;
        }, parameter => SignedIn && !Busy && parameter is AccountPublicationRow { CanEdit: true });
    }

    public event Action<IReadOnlyList<CatalogOwnPublication>>? PublicationsLoaded;

    public bool Enabled => client is not null;
    public bool SignedIn => client?.Account is not null;
    public bool ShowSignIn => Enabled && !SignedIn;
    public bool IsAdministrator => client?.Account?.IsAdministrator == true;
    public string Email => client?.Account?.Email ?? "";
    private bool editing;
    public bool IsEditing
    {
        get => editing;
        private set { if (Set(ref editing, value)) CommandManager.InvalidateRequerySuggested(); }
    }
    public string DisplayName => client?.Account?.Nickname ?? "Войти";
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" :
        System.Globalization.StringInfo.GetNextTextElement(DisplayName.Trim()).ToUpperInvariant();
    public ImageSource? SavedAvatar => SolutionCover.Decode(client?.Account?.Avatar);
    public string PhotoAction => avatar is null ? "Выбрать фото" : "Сменить фото";
    public bool HasChanges => client?.Account is { } account &&
        (Nickname.Trim() != account.Nickname || avatar != account.Avatar);
    public string Nickname
    {
        get => nickname;
        set
        {
            if (!Set(ref nickname, value)) return;
            Raise(nameof(HasChanges));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public ImageSource? Avatar => SolutionCover.Decode(avatar);
    public string Message { get => message; private set => Set(ref message, value); }
    public bool HasError { get => hasError; private set => Set(ref hasError, value); }
    public bool EmailAlreadyRegistered { get => emailAlreadyRegistered; private set => Set(ref emailAlreadyRegistered, value); }
    public TimeSpan? RetryAfter { get; private set; }
    public bool Busy { get => busy; private set => Set(ref busy, value); }
    public IReadOnlyList<AccountPublicationRow> Publications { get => publications; private set => Set(ref publications, value); }
    public ICommand RefreshCommand { get; }
    public ICommand LogOutCommand { get; }
    public ICommand BeginEditCommand { get; }
    public ICommand CancelEditCommand { get; }
    public ICommand SaveProfileCommand { get; }
    public ICommand ChooseAvatarCommand { get; }
    public ICommand RemoveAvatarCommand { get; }
    public ICommand EditPublicationCommand { get; }

    public Task<bool> SendCodeAsync(string email, bool reset) => RunAsync(async () =>
    {
        await client!.RequestCodeAsync(email, reset);
        Message = "Проверьте почту. Письмо с кодом может идти до двух минут.";
    });

    public Task<bool> SignInAsync(string email, string password) => RunAsync(async () =>
    {
        await client!.LoginAsync(new(email, password));
        ReloadAccount();
        await LoadAsync();
    });

    public Task<bool> RegisterAsync(string email, string code, string password, string name) => RunAsync(async () =>
    {
        await client!.RegisterAsync(new(email, code, password, name));
        ReloadAccount();
        await LoadAsync();
    });

    public Task<bool> ResetPasswordAsync(string email, string code, string password) =>
        RunAsync(() => client!.ResetPasswordAsync(new(email, code, password)));

    public void ConfirmPasswordReset() => Message = "Пароль изменён.";

    private DateTimeOffset nextRefresh;

    internal async Task RefreshSavedAccountAsync()
    {
        if (client?.Account is not { } previous || Busy || DateTimeOffset.UtcNow < nextRefresh) return;
        nextRefresh = DateTimeOffset.UtcNow.AddMinutes(2);
        try
        {
            await client.RefreshAccountAsync();
            nextRefresh = DateTimeOffset.UtcNow.AddHours(12);
            if (client.Account is { } updated && updated.Id == previous.Id && updated != previous && !Busy)
            {
                if (!IsEditing && Nickname == previous.Nickname && avatar == previous.Avatar) LoadProfile();
                else UpdateIdentity();
                Raise(nameof(Email));
                Raise(nameof(IsAdministrator));
                accountChanged();
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException
            or UnauthorizedAccessException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            // The client evicts only a rejected session. Offline and transient failures preserve the local account.
        }
    }

    public void OnOpened()
    {
        if (!SignedIn && !Busy) ClearMessage();
        if (RefreshCommand.CanExecute(null)) RefreshCommand.Execute(null);
    }

    private async Task LoadAsync()
    {
        var own = await client!.LoadMyPublicationsAsync();
        Publications = own.Select(item => new AccountPublicationRow(item)).ToArray();
        PublicationsLoaded?.Invoke(own);
    }

    private async Task<bool> RunAsync(Func<Task> action)
    {
        if (client is null || Busy) return false;
        Busy = true;
        ClearMessage();
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await action();
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or IOException or OperationCanceledException)
        {
            if (error is EmailAlreadyRegisteredException) EmailAlreadyRegistered = true;
            if (error is CodeRetryException retry) RetryAfter = retry.Delay;
            ShowError(error switch
            {
                HttpRequestException => "Нет связи с каталогом. Проверьте подключение.",
                OperationCanceledException => "Сервер не ответил вовремя. Повторите попытку.",
                _ => error.Message
            });
            return false;
        }
        finally
        {
            Busy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void ShowError(string text)
    {
        HasError = true;
        Message = text;
    }

    public void ClearMessage()
    {
        Message = "";
        HasError = false;
        EmailAlreadyRegistered = false;
        RetryAfter = null;
    }

    private void LoadProfile()
    {
        IsEditing = false;
        Nickname = client?.Account?.Nickname ?? "";
        SetAvatar(client?.Account?.Avatar);
        UpdateIdentity();
    }

    private void UpdateIdentity()
    {
        Raise(nameof(DisplayName));
        Raise(nameof(Initial));
        Raise(nameof(SavedAvatar));
        Raise(nameof(HasChanges));
    }

    private void ReloadAccount()
    {
        LoadProfile();
        Publications = [];
        Raise(nameof(SignedIn));
        Raise(nameof(IsAdministrator));
        Raise(nameof(ShowSignIn));
        Raise(nameof(Email));
        accountChanged();
    }

    private void SetAvatar(string? value)
    {
        avatar = value;
        Raise(nameof(Avatar));
        Raise(nameof(PhotoAction));
        Raise(nameof(HasChanges));
        CommandManager.InvalidateRequerySuggested();
    }
}

internal sealed record AccountPublicationRow(CatalogOwnPublication Publication)
{
    public string Title => Publication.Solution.Name;
    public ImageSource? Cover => SolutionCover.Decode(Publication.Solution.CoverImage);
    public string Category => Publication.Solution.Category == ProfileCategory.Games ? "Игры" : "Сервисы";
    public bool CanEdit => Publication.Status != "removed";
    public string State => Publication.Status switch
    {
        "approved" => "Опубликовано",
        "rejected" => Publication.RejectionReason is { Length: > 0 } reason ? $"Отклонено. {reason}" : "Отклонено",
        "removed" => "Снято администратором",
        _ => "На проверке"
    };
}
