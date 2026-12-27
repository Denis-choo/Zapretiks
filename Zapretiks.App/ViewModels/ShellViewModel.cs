using System.Windows.Input;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal sealed class ShellViewModel : ViewModel
{
    private readonly Session session;
    private readonly CatalogViewModel catalog;
    private readonly LibraryViewModel library;
    private readonly AccountViewModel account;
    private readonly (string Key, string Title, ViewModel Page)[] pages;
    private int currentPageIndex;
    private ProfileRow? discussionAfterLogin;
    private string? notice;
    private bool isNoticeVisible;
    private int noticeVersion;
    private string noticeKind = "Information";
    private bool initialized;
    private bool isOnboarding;

    public ShellViewModel(Session session, ICatalogService catalogService, IProfileTransfer transfer,
        IConfigurationPreview preview, ICommunityCatalog? community = null,
        IStartupRegistration? startup = null, bool trayAvailable = false)
    {
        this.session = session;
        NavigateCommand = session.Command(parameter =>
        {
            if (parameter is string key)
                Navigate(key);
            return Task.CompletedTask;
        });
        ChooseFolderCommand = session.Command(async () =>
        {
            if (await session.ChooseFolderAsync())
                IsOnboarding = false;
        }, () => session.CanChooseFolder);
        SkipOnboardingCommand = session.Action(() => IsOnboarding = false);
        var showOnboarding = session.Action(() => IsOnboarding = true);
        var openCatalog = session.Command(OpenCatalogFromLibrary);
        DismissNoticeCommand = session.Action(() => IsNoticeVisible = false);

        session.SolutionEditor = preview as IConfigurationEditor;
        library = new LibraryViewModel(session, transfer, preview, openCatalog, community);
        bool OpenLibraryForAction()
        {
            Navigate("Library");
            if (library.IsBrowsing)
                return true;
            session.Notify("Сохраните или отмените открытый черновик решения.");
            return false;
        }
        void OpenLibraryItem(string id)
        {
            if (OpenLibraryForAction())
                library.SelectedItem = library.Items.FirstOrDefault(row =>
                    string.Equals(row.Id, id, StringComparison.OrdinalIgnoreCase));
        }
        library.OpenAccountCommand = session.Action(() => Navigate("Account"));
        catalog = new CatalogViewModel(session, catalogService, OpenLibraryItem, community);
        catalog.PublicationsLoaded += library.SetCatalogEditions;
        library.Published += catalog.RefreshAfterPublication;
        catalog.OpenAccountCommand = session.Action(() =>
        {
            discussionAfterLogin = catalog.IsDetailOpen ? catalog.SelectedItem : null;
            Navigate("Account");
        });
        catalog.CreateSolutionCommand = session.Command(() =>
        {
            if (OpenLibraryForAction() && library.CreateCommand.CanExecute(null)) library.CreateCommand.Execute(null);
            return Task.CompletedTask;
        }, () => session.CanSave);
        account = new AccountViewModel(session, community as CommunityCatalogClient, () =>
        {
            library.AccountChanged();
            catalog.AccountChanged();
            if (discussionAfterLogin is { } row && CurrentPage is AccountViewModel { SignedIn: true })
            {
                Navigate("Catalog");
                catalog.OpenDetails(row, showDiscussion: true);
            }
        }, publication =>
        {
            if (OpenLibraryForAction())
                _ = library.EditPublicationAsync(publication);
        });
        account.PublicationsLoaded += library.RememberPublications;
        var browseFromHome = session.Command(parameter =>
        {
            Navigate("Catalog");
            if (parameter is ProfileRow row)
                catalog.OpenDetails(row);
            else
                catalog.ResetFiltersCommand.Execute(null);
            return Task.CompletedTask;
        });
        var home = new HomeViewModel(session, catalog, browseFromHome, session.Action(() => Navigate("Settings")));
        Startup = new StartupViewModel(session, startup, trayAvailable);
        var settings = new SettingsViewModel(session, showOnboarding, Startup);

        pages =
        [
            ("Home", "Обзор", home),
            ("Catalog", "Каталог", catalog),
            ("Library", "Мои решения", library),
            ("Account", "Аккаунт", account),
            ("Settings", "Настройки", settings)
        ];

        session.Notification += (message, kind) =>
        {
            Set(ref noticeKind, kind.ToString(), nameof(NoticeKind));
            Notice = message;
            IsNoticeVisible = !string.IsNullOrEmpty(message);
            ++noticeVersion;
            if (kind == NotificationKind.Success)
                _ = DismissSuccessAsync(noticeVersion);
        };
    }

    private async Task DismissSuccessAsync(int version)
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (version == noticeVersion)
            IsNoticeVisible = false;
    }

    public StartupViewModel Startup { get; }
    public AccountViewModel Account => account;
    public CatalogViewModel Catalog => catalog;
    public ViewModel CurrentPage => pages[CurrentPageIndex].Page;
    public string PageTitle => pages[CurrentPageIndex].Title;
    public string SelectedPageKey => pages[CurrentPageIndex].Key;
    public int CurrentPageIndex => currentPageIndex;
    public bool IsOnboarding { get => isOnboarding; private set => Set(ref isOnboarding, value); }
    public bool CanNavigateWithWheel => initialized && !IsOnboarding && !catalog.IsDetailOpen;
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public string NoticeKind => noticeKind;
    public bool IsNoticeVisible { get => isNoticeVisible; private set => Set(ref isNoticeVisible, value); }
    public ICommand NavigateCommand { get; }
    public ICommand ChooseFolderCommand { get; }
    public ICommand SkipOnboardingCommand { get; }
    public ICommand DismissNoticeCommand { get; }

    public async Task InitializeAsync(bool startAtLogin = false)
    {
        await Task.WhenAll(session.InitializeAsync(startAtLogin), catalog.LoadAsync());
        initialized = true;
        if (startAtLogin) _ = account.RefreshSavedAccountAsync();
        else WindowOpened();
    }

    public void WindowOpened()
    {
        if (!initialized) return;
        _ = account.RefreshSavedAccountAsync();
        if (SelectedPageKey == "Home") catalog.LoadCommunityWhenOpened();
        LoadCurrentPage();
    }

    public bool TryNavigateAdjacent(int direction) =>
        CanNavigateWithWheel && NavigateTo(CurrentPageIndex + direction);

    private Task OpenCatalogFromLibrary(object? parameter)
    {
        Navigate("Catalog");
        if (parameter is ProfileRow { IsCommunityPublication: true } row)
            catalog.OpenDetails(row);
        return Task.CompletedTask;
    }

    private void Navigate(string key) => NavigateTo(Array.FindIndex(pages, page => page.Key == key));

    private bool NavigateTo(int index)
    {
        if (index < 0 || index >= pages.Length || !Set(ref currentPageIndex, index, nameof(CurrentPageIndex)))
            return false;

        if (NoticeKind == NotificationKind.Success.ToString()) IsNoticeVisible = false;
        if (CurrentPage != account) discussionAfterLogin = null;
        if (CurrentPage != catalog)
            catalog.IsDetailOpen = false;
        Raise(nameof(SelectedPageKey));
        Raise(nameof(CurrentPage));
        Raise(nameof(PageTitle));
        LoadCurrentPage();
        return true;
    }

    private void LoadCurrentPage()
    {
        if (!initialized) return;
        if (SelectedPageKey == "Catalog")
            catalog.LoadCommunityWhenOpened();
        if (SelectedPageKey == "Library")
            library.RefreshSubmissionsWhenOpened();
        if (SelectedPageKey == "Settings")
            Startup.Reload();
        if (SelectedPageKey == "Account")
            account.OnOpened();
    }
}
