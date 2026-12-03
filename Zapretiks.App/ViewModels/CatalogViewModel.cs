using System.Diagnostics;
using System.Windows.Input;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed class CatalogViewModel : ViewModel
{
    private const string AllCategories = "Все";
    private const string AllSources = "Все публикации";
    private const string Verified = "Проверенные";
    private const string Community = "Сообщество";
    private const string Demo = "Демо";
    private const string References = "На проверке";
    private readonly Session session;
    private readonly ICatalogService catalog;
    private readonly ICommunityCatalog? community;
    private IReadOnlyList<SolutionProfile> builtIn = [];
    private IReadOnlyList<SolutionProfile> published = [];
    private IReadOnlyList<SolutionProfile> profiles = [];
    private IReadOnlyList<ProfileRow> items = [];
    private ProfileRow? selectedItem;
    private string searchText = string.Empty;
    private string selectedCategory = AllCategories;
    private string selectedSource = AllSources;
    private string? statusMessage;
    private IReadOnlyList<string> sources = [AllSources];
    private bool communityRequested;
    private bool isRefreshingCommunity;
    private string? communityStatus;

    public CatalogViewModel(Session session, ICatalogService catalog, Action<string> openInLibrary)
        : this(session, catalog, openInLibrary, null) { }

    public CatalogViewModel(Session session, ICatalogService catalog, Action<string> openInLibrary,
        ICommunityCatalog? community)
    {
        this.session = session;
        this.catalog = catalog;
        this.community = community;
        RefreshCommunityCommand = session.Command(RefreshCommunityAsync, () => HasCommunity && !IsRefreshingCommunity);
        ResetFiltersCommand = session.Action(ResetFilters);
        InstallCommand = session.Command(ToggleInstallationAsync,
            parameter => session.CanSave && (parameter as ProfileRow ?? SelectedItem) is { SharesLocalId: false, IsReference: false });
        OpenReferenceCommand = session.Command(parameter =>
        {
            if ((parameter as ProfileRow ?? SelectedItem)?.Profile.ReportUrl is { } url)
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return Task.CompletedTask;
        }, parameter => (parameter as ProfileRow ?? SelectedItem) is { IsReference: true });
        OpenInLibraryCommand = session.Action(() =>
        {
            if (SelectedItem is { IsInstalled: true } row)
                openInLibrary(row.Id);
        });
        session.Changed += Refresh;
    }

    public IReadOnlyList<string> Categories { get; } = [AllCategories, "Игры", "Сервисы"];
    public IReadOnlyList<string> Sources => sources;
    public bool HasSourceFilter => Sources.Count > 2;
    public bool HasCommunity => community is not null;
    public bool IsRefreshingCommunity { get => isRefreshingCommunity; private set => Set(ref isRefreshingCommunity, value); }
    public string? CommunityStatus { get => communityStatus; private set => Set(ref communityStatus, value); }
    public bool HasReferences => profiles.Any(profile => profile.ReportUrl is not null);
    public bool HasOnlyExamples => !HasReferences && profiles.Count > 0 && profiles.All(profile => profile.IsDemo);
    public IReadOnlyList<ProfileRow> Items => items;
    public bool HasItems => Items.Count > 0;
    public bool HasFilters => SearchText.Length > 0 || SelectedCategory != AllCategories || SelectedSource != AllSources;
    public ProfileRow? SelectedItem
    {
        get => selectedItem;
        set { if (Set(ref selectedItem, value)) StatusMessage = null; }
    }
    public string? StatusMessage { get => statusMessage; private set => Set(ref statusMessage, value); }
    public ICommand ResetFiltersCommand { get; }
    public ICommand RefreshCommunityCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand OpenInLibraryCommand { get; }
    public ICommand OpenReferenceCommand { get; }

    public string SearchText
    {
        get => searchText;
        set { if (Set(ref searchText, value)) Refresh(); }
    }

    public string SelectedCategory
    {
        get => selectedCategory;
        set { if (Set(ref selectedCategory, value)) Refresh(); }
    }

    public string SelectedSource
    {
        get => selectedSource;
        set { if (sources.Contains(value) && Set(ref selectedSource, value)) Refresh(); }
    }

    public async Task LoadAsync()
    {
        try
        {
            builtIn = await catalog.LoadAsync();
            RebuildCatalog();
        }
        catch (Exception error)
        {
            StatusMessage = "Не удалось загрузить локальный каталог.";
            session.Report(error);
        }
    }

    public void LoadCommunityWhenOpened()
    {
        if (HasCommunity && !communityRequested)
            RefreshCommunityCommand.Execute(null);
    }

    public async Task RefreshCommunityAsync()
    {
        if (community is null || IsRefreshingCommunity) return;
        communityRequested = true;
        IsRefreshingCommunity = true;
        CommunityStatus = "Загружаем решения сообщества…";
        try
        {
            published = await community.LoadPublishedAsync();
            RebuildCatalog();
            CommunityStatus = published.Count > 0
                ? $"Опубликовано решений от сообщества: {published.Count}."
                : "Публикаций от сообщества пока нет.";
        }
        catch (Exception)
        {
            CommunityStatus = published.Count > 0
                ? "Не удалось обновить каталог. Показаны ранее загруженные решения."
                : "Не удалось загрузить каталог сообщества. Встроенные карточки доступны.";
        }
        finally
        {
            IsRefreshingCommunity = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void RebuildCatalog()
    {
        var ids = builtIn.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        profiles = [.. published.Where(item => ids.Add(item.Id)), .. builtIn];
        UpdateSources();
        Refresh();
    }

    private async Task ToggleInstallationAsync(object? parameter)
    {
        var row = parameter as ProfileRow ?? SelectedItem;
        if (row is null)
            return;

        await session.UpdateAsync(state =>
        {
            var current = state.Profiles.FirstOrDefault(item => SameId(row, item.Profile));
            if (current is not null && (!row.IsInstalled || current.Profile.Source != row.Profile.Source))
                throw new InvalidOperationException("Решение с этим идентификатором уже есть в библиотеке.");
            return state with
            {
                Profiles = row.IsInstalled
                    ? state.Profiles.Where(item => !SameId(row, item.Profile)).ToArray()
                    : [.. state.Profiles, new InstalledProfile(row.Profile, IsEnabled: false)]
            };
        });
        StatusMessage = row.IsInstalled ? $"Решение «{row.Title}» удалено из библиотеки." : $"Решение «{row.Title}» сохранено в библиотеке.";
    }

    private void Refresh()
    {
        var previousId = SelectedItem?.Id;
        var installed = session.State.Profiles.ToDictionary(item => item.Profile.Id, StringComparer.OrdinalIgnoreCase);
        var query = SearchText.Trim();
        var rows = profiles.Select(profile =>
        {
            installed.TryGetValue(profile.Id, out var saved);
            return new ProfileRow(profile, saved is not null, saved?.IsEnabled == true)
            {
                SharesLocalId = saved is not null && saved.Profile.Source != profile.Source
            };
        });
        items = rows.Where(row => (SelectedCategory == AllCategories || row.CategoryLabel == SelectedCategory)
            && MatchesSource(row)
            && MatchesQuery(row.Profile, query)).ToArray();
        Raise(nameof(Items));
        Raise(nameof(HasItems));
        Raise(nameof(HasFilters));
        selectedItem = items.FirstOrDefault(row => row.Id == previousId) ?? items.FirstOrDefault();
        Raise(nameof(SelectedItem));
    }

    private static bool MatchesQuery(SolutionProfile profile, string query) =>
        query.Length == 0 ||
        profile.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        profile.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        profile.IncludeDomains.Concat(profile.ExcludeDomains).Concat(profile.IncludeNetworks).Concat(profile.ExcludeNetworks)
            .Any(address => address.Contains(query, StringComparison.OrdinalIgnoreCase));

    private void UpdateSources()
    {
        var available = new List<string> { AllSources };
        if (profiles.Any(profile => profile.IsVerified && !profile.IsDemo))
            available.Add(Verified);
        if (profiles.Any(profile => !profile.IsVerified && !profile.IsDemo))
            available.Add(Community);
        if (HasReferences)
            available.Add(References);
        if (profiles.Any(profile => profile.IsDemo && profile.ReportUrl is null))
            available.Add(Demo);
        sources = available;
        if (!sources.Contains(selectedSource))
            selectedSource = AllSources;

        Raise(nameof(Sources));
        Raise(nameof(SelectedSource));
        Raise(nameof(HasSourceFilter));
        Raise(nameof(HasOnlyExamples));
        Raise(nameof(HasReferences));
    }

    private bool MatchesSource(ProfileRow row) => SelectedSource switch
    {
        Verified => row.Profile.IsVerified && !row.IsDemo,
        Community => !row.IsDemo && !row.Profile.IsVerified,
        Demo => row.IsDemo && !row.IsReference,
        References => row.IsReference,
        _ => true
    };

    private void ResetFilters()
    {
        Set(ref searchText, string.Empty, nameof(SearchText));
        Set(ref selectedCategory, AllCategories, nameof(SelectedCategory));
        Set(ref selectedSource, AllSources, nameof(SelectedSource));
        Refresh();
    }

    private static bool SameId(ProfileRow row, SolutionProfile profile) =>
        string.Equals(row.Id, profile.Id, StringComparison.OrdinalIgnoreCase);
}
