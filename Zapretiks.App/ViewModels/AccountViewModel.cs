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
    private bool busy;
    private IReadOnlyList<AccountPublicationRow> publications = [];
    private IReadOnlyList<AccountReviewRow> queue = [];
    private AccountReviewRow? selectedReview;

    public AccountViewModel(Session session, CommunityCatalogClient? client, Action accountChanged,
        Action<CatalogOwnPublication> editPublication)
    {
        this.client = client;
        this.accountChanged = accountChanged;
        this.editPublication = editPublication;
        RefreshCommand = session.Command(() => RunAsync(LoadAsync), () => SignedIn && !Busy);
        LogOutCommand = session.Command(() => RunAsync(async () =>
        {
            try { await client!.LogOutAsync(); }
            finally { ReloadAccount(); }
        }), () => SignedIn && !Busy);
        SaveProfileCommand = session.Command(() => RunAsync(async () =>
        {
            await client!.UpdateProfileAsync(new(Nickname, avatar));
            LoadProfile();
            accountChanged();
            Message = "Профиль обновлён.";
        }), () => SignedIn && !Busy);
        ChooseAvatarCommand = session.Command(() => RunAsync(async () =>
        {
            if (session.Dialogs.ChooseCover("Выберите аватар") is { } path)
                SetAvatar(await SolutionCover.ReadFileAsync(path, 192, 64 * 1024));
        }), () => SignedIn && !Busy);
        RemoveAvatarCommand = session.Command(_ =>
        {
            SetAvatar(null);
            return Task.CompletedTask;
        }, _ => SignedIn && !Busy && avatar is not null);
        EditPublicationCommand = session.Command(parameter =>
        {
            if (parameter is AccountPublicationRow row && row.CanEdit)
                this.editPublication(row.Publication);
            return Task.CompletedTask;
        }, parameter => SignedIn && !Busy && parameter is AccountPublicationRow { CanEdit: true });
        ApproveCommand = session.Command(() => ReviewAsync(true), () => IsAdministrator && !Busy && SelectedReview is not null);
        RejectCommand = session.Command(() => ReviewAsync(false), () => IsAdministrator && !Busy && SelectedReview is not null);
    }

    public bool Enabled => client is not null;
    public bool SignedIn => client?.Account is not null;
    public bool ShowSignIn => Enabled && !SignedIn;
    public bool IsAdministrator => client?.Account?.IsAdministrator == true;
    public string Email => client?.Account?.Email ?? "";
    public string Nickname { get => nickname; set => Set(ref nickname, value); }
    public ImageSource? Avatar => SolutionCover.Decode(avatar);
    public string Message { get => message; private set => Set(ref message, value); }
    public bool HasError { get => hasError; private set => Set(ref hasError, value); }
    public TimeSpan? RetryAfter { get; private set; }
    public bool Busy { get => busy; private set => Set(ref busy, value); }
    public IReadOnlyList<AccountPublicationRow> Publications { get => publications; private set => Set(ref publications, value); }
    public IReadOnlyList<AccountReviewRow> Queue { get => queue; private set => Set(ref queue, value); }
    public AccountReviewRow? SelectedReview { get => selectedReview; set => Set(ref selectedReview, value); }
    public string RejectionReason { get; set; } = "";
    public ICommand RefreshCommand { get; }
    public ICommand LogOutCommand { get; }
    public ICommand SaveProfileCommand { get; }
    public ICommand ChooseAvatarCommand { get; }
    public ICommand RemoveAvatarCommand { get; }
    public ICommand EditPublicationCommand { get; }
    public ICommand ApproveCommand { get; }
    public ICommand RejectCommand { get; }

    public Task<bool> SendCodeAsync(string email, bool reset) => RunAsync(async () =>
    {
        await client!.RequestCodeAsync(email, reset);
        Message = "Письмо отправлено.";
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

    public void OnOpened()
    {
        if (RefreshCommand.CanExecute(null)) RefreshCommand.Execute(null);
    }

    private async Task LoadAsync()
    {
        var own = await client!.LoadMyPublicationsAsync();
        Publications = own.Select(item => new AccountPublicationRow(item)).ToArray();
        if (!IsAdministrator) return;
        var previous = SelectedReview?.Id;
        Queue = (await client.LoadReviewQueueAsync()).Select(item => new AccountReviewRow(item.Id,
            new ProfileRow(item.Solution, false))).ToArray();
        SelectedReview = Queue.FirstOrDefault(item => item.Id == previous) ?? Queue.FirstOrDefault();
    }

    private Task ReviewAsync(bool approve) => RunAsync(async () =>
    {
        if (SelectedReview is not { } review) return;
        await client!.ReviewAsync(review.Id, approve, RejectionReason.Trim());
        RejectionReason = "";
        Raise(nameof(RejectionReason));
        Message = approve ? "Решение опубликовано." : "Заявка отклонена.";
        accountChanged();
        await LoadAsync();
    });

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
            if (error is UnauthorizedAccessException && !SignedIn) ReloadAccount();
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
        RetryAfter = null;
    }

    private void LoadProfile()
    {
        Nickname = client?.Account?.Nickname ?? "";
        SetAvatar(client?.Account?.Avatar);
    }

    private void ReloadAccount()
    {
        LoadProfile();
        Publications = [];
        Queue = [];
        SelectedReview = null;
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
        CommandManager.InvalidateRequerySuggested();
    }
}

internal sealed record AccountPublicationRow(CatalogOwnPublication Publication)
{
    public string Title => Publication.Solution.Name;
    public bool CanEdit => Publication.Status != "removed";
    public string State => Publication.Status switch
    {
        "approved" => "Опубликовано",
        "rejected" => Publication.RejectionReason is { Length: > 0 } reason ? $"Отклонено. {reason}" : "Отклонено",
        "removed" => "Снято администратором",
        _ => "На проверке"
    };
}

internal sealed record AccountReviewRow(Guid Id, ProfileRow Profile)
{
    public string Title => Profile.Title;
}
