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
    private string? notice;
    private string noticeKind = "Information";
    private bool initialized;
    private bool isOnboarding;

    public ShellViewModel(Session session, ICatalogService catalogService, IProfileTransfer transfer,
        IConfigurationPreview preview, ICommunityCatalog? community = null)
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
        var openCatalog = session.Action(() => Navigate("Catalog"));
        DismissNoticeCommand = session.Action(() => Notice = null);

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
        var openAccount = session.Action(() => Navigate("Account"));
        library.OpenAccountCommand = openAccount;
        catalog = new CatalogViewModel(session, catalogService, OpenLibraryItem, community) { OpenAccountCommand = openAccount };
        account = new AccountViewModel(session, community as CommunityCatalogClient, () =>
        {
            library.AccountChanged();
            catalog.AccountChanged();
        }, publication =>
        {
            if (OpenLibraryForAction())
                _ = library.EditPublicationAsync(publication);
        });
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
        var settings = new SettingsViewModel(session, showOnboarding);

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
        };
    }

    public AccountViewModel Account => account;
    public ViewModel CurrentPage => pages[CurrentPageIndex].Page;
    public string PageTitle => pages[CurrentPageIndex].Title;
    public string SelectedPageKey => pages[CurrentPageIndex].Key;
    public int CurrentPageIndex => currentPageIndex;
    public bool IsOnboarding { get => isOnboarding; private set => Set(ref isOnboarding, value); }
    public bool CanNavigateWithWheel => initialized && !IsOnboarding;
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public string NoticeKind => noticeKind;
    public ICommand NavigateCommand { get; }
    public ICommand ChooseFolderCommand { get; }
    public ICommand SkipOnboardingCommand { get; }
    public ICommand DismissNoticeCommand { get; }

    public async Task InitializeAsync()
    {
        await Task.WhenAll(session.InitializeAsync(), catalog.LoadAsync());
        initialized = true;
        catalog.LoadCommunityWhenOpened();
        LoadCurrentPage();
    }

    public bool TryNavigateAdjacent(int direction) =>
        CanNavigateWithWheel && NavigateTo(CurrentPageIndex + direction);

    private void Navigate(string key) => NavigateTo(Array.FindIndex(pages, page => page.Key == key));

    private bool NavigateTo(int index)
    {
        if (index < 0 || index >= pages.Length || !Set(ref currentPageIndex, index, nameof(CurrentPageIndex)))
            return false;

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
        if (SelectedPageKey == "Account")
            account.OnOpened();
    }
}
