using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
using System.Windows.Media;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal sealed partial class CatalogViewModel : ViewModel
{
    private const string AllCategories = "Все";
    private const string Solutions = "Все решения";
    private const string Verified = "Проверенные";
    private const string Community = "Сообщество";
    private const string Demo = "Учебные примеры";
    private const string References = "Обсуждения";
    private const string ProjectAuthor = "От автора";
    private readonly Session session;
    private readonly ICatalogService catalog;
    private readonly ICommunityCatalog? community;
    private CommunityCatalogClient? WebCatalog => community as CommunityCatalogClient;
    private IReadOnlyDictionary<string, CatalogPublicationInfo> metadata = new Dictionary<string, CatalogPublicationInfo>();
    private readonly Dictionary<Guid, CatalogAuthor> authors = new();
    private IReadOnlyList<SolutionProfile> builtIn = [];
    private IReadOnlyList<SolutionProfile> published = [];
    private IReadOnlyList<SolutionProfile> profiles = [];
    private IReadOnlyList<ProfileRow> items = [];
    private ProfileRow? selectedItem;
    private string searchText = string.Empty;
    private string selectedCategory = AllCategories;
    private string selectedSource = Solutions;
    private string? statusMessage;
    private IReadOnlyList<string> sources = [Solutions];
    private bool communityRequested;
    private bool refreshAfterLoad;
    private bool isRefreshingCommunity;
    private bool isDetailOpen;
    private string? communityStatus;
    private int orderIndex, ratingFilterIndex, dateFilterIndex;
    private ImageSource? selectedAuthorAvatar;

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
        ResetExtraFiltersCommand = session.Action(ResetExtraFilters);
        InstallCommand = session.Command(SaveToLibraryAsync,
            parameter => session.CanSave && (parameter as ProfileRow ?? SelectedItem) is { IsInstalled: false, IsReference: false });
        OpenReferenceCommand = session.Command(parameter =>
        {
            if ((parameter as ProfileRow ?? SelectedItem)?.Profile.ReportUrl is { } url)
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return Task.CompletedTask;
        }, parameter => (parameter as ProfileRow ?? SelectedItem) is { IsReference: true });
        OpenInLibraryCommand = session.Command(parameter =>
        {
            if ((parameter as ProfileRow ?? SelectedItem) is { IsInstalled: true } row)
                openInLibrary(row.Id);
            return Task.CompletedTask;
        });
        ConfigureDiscussion();
        ConfigureInstallation();
        DeletePublicationCommand = session.Command(DeleteSelectedAsync, () => CanDeleteSelected && !IsRefreshingCommunity);
        session.Changed += Refresh;
    }

    public IReadOnlyList<string> Categories { get; } = [AllCategories, "Игры", "Сервисы"];
    public IReadOnlyList<string> Sources => sources;
    public bool HasSourceFilter => Sources.Count > 1;
    public event Action<IReadOnlyList<SolutionProfile>>? PublicationsLoaded;
    public bool HasCommunity => community is not null;
    public bool IsRefreshingCommunity
    {
        get => isRefreshingCommunity;
        private set { if (Set(ref isRefreshingCommunity, value)) Raise(nameof(EmptyHint)); }
    }
    public string? CommunityStatus
    {
        get => communityStatus;
        private set { if (Set(ref communityStatus, value)) Raise(nameof(EmptyHint)); }
    }
    public IReadOnlyList<ProfileRow> Items => items;
    public IReadOnlyList<ProfileRow> Featured { get; private set; } = [];
    public bool HasFeatured => Featured.Count > 0;
    public bool HasItems => Items.Count > 0;
    public int ActiveFilters => (SelectedSource != Solutions ? 1 : 0) +
        (RatingFilterIndex > 0 ? 1 : 0) + (DateFilterIndex > 0 ? 1 : 0);
    public string FiltersLabel => ActiveFilters > 0 ? $"Фильтры ({ActiveFilters})" : "Фильтры";
    public bool HasFilters => !string.IsNullOrWhiteSpace(SearchText) || SelectedCategory != AllCategories || ActiveFilters > 0;
    public IReadOnlyList<string> SortOptions { get; } = ["Сначала новые", "По рейтингу", "По популярности", "По названию", "Недавно обновлены"];
    public IReadOnlyList<string> RatingFilters { get; } = ["Любые", "Лайков больше", "Есть оценки"];
    public IReadOnlyList<string> DateFilters { get; } = ["За всё время", "За неделю", "За месяц"];
    public int OrderIndex { get => orderIndex; set { if (Set(ref orderIndex, value)) Refresh(); } }
    public int RatingFilterIndex { get => ratingFilterIndex; set { if (Set(ref ratingFilterIndex, value)) Refresh(); } }
    public int DateFilterIndex { get => dateFilterIndex; set { if (Set(ref dateFilterIndex, value)) Refresh(); } }
    public bool HasMetadata => metadata.Count > 0;
    public bool HasExtraFilters => HasSourceFilter || HasMetadata;
    public bool CanDeleteSelected => WebCatalog?.Account?.IsAdministrator == true && SelectedItem is { IsCommunityPublication: true };
    public ImageSource? SelectedAuthorAvatar { get => selectedAuthorAvatar; private set => Set(ref selectedAuthorAvatar, value); }
    public string EmptyHint => IsRefreshingCommunity || (HasCommunity && !communityRequested) ? "Загрузка каталога…"
        : CommunityStatus ?? (HasFilters ? "Ничего не найдено" : HasCommunity ? "Публикаций пока нет" : "Каталог не подключён");
    public bool IsDetailOpen
    {
        get => isDetailOpen;
        set
        {
            if (isDetailOpen == value) return;
            if (!value) RememberDraft();
            Set(ref isDetailOpen, value);
            StatusMessage = null;
            ResetDetails();
            if (value) _ = LoadSelectedAuthorAsync(SelectedItem?.Publication?.AuthorId);
        }
    }
    public ProfileRow? SelectedItem
    {
        get => selectedItem;
        set
        {
            if (!Set(ref selectedItem, value)) return;
            StatusMessage = null;
            if (IsDetailOpen) ResetDetails();
            RaiseSelectedActions();
        }
    }
    public string? StatusMessage { get => statusMessage; private set => Set(ref statusMessage, value); }
    public ICommand ResetFiltersCommand { get; }
    public ICommand ResetExtraFiltersCommand { get; }
    public ICommand RefreshCommunityCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand OpenInLibraryCommand { get; }
    public ICommand OpenReferenceCommand { get; }
    public ICommand DeletePublicationCommand { get; }
    public ICommand? CreateSolutionCommand { get; set; }
    public ICommand? OpenAccountCommand { get; set; }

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

    public bool ShowDiscussionOnOpen { get; private set; }

    public void OpenDetails(ProfileRow row, bool showDiscussion = false)
    {
        if (!Items.Any(item => item.Id == row.Id)) ResetFilters();
        if (Items.FirstOrDefault(item => item.Id == row.Id) is not { } current) return;
        SelectedItem = current;
        ShowDiscussionOnOpen = showDiscussion;
        IsDetailOpen = true;
    }

    internal void RefreshAfterPublication()
    {
        if (IsRefreshingCommunity) refreshAfterLoad = true;
        else _ = RefreshCommunityAsync();
    }

    public async Task RefreshCommunityAsync()
    {
        if (community is null || IsRefreshingCommunity) return;
        communityRequested = true;
        IsRefreshingCommunity = true;
        CommunityStatus = null;
        try
        {
            if (WebCatalog is { UsesTatNet: true } tatNet)
            {
                var (snapshot, offline) = await tatNet.LoadSnapshotAsync(session.DataDirectory);
                metadata = snapshot.Metadata.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
                published = snapshot.Solutions;
                if (offline) CommunityStatus = "Нет связи. Показана последняя сохранённая версия каталога.";
            }
            else
            {
                var incoming = await community.LoadPublishedAsync();
                metadata = WebCatalog is { } catalogClient
                    ? (await catalogClient.LoadMetadataAsync()).ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, CatalogPublicationInfo>();
                published = incoming;
            }
            authors.Clear();
            RebuildCatalog();
        }
        catch (Exception)
        {
            CommunityStatus = published.Count > 0 ? "Не удалось обновить каталог" : "Сервер каталога недоступен";
        }
        finally
        {
            IsRefreshingCommunity = false;
            CommandManager.InvalidateRequerySuggested();
            if (refreshAfterLoad)
            {
                refreshAfterLoad = false;
                _ = RefreshCommunityAsync();
            }
        }
    }

    public void AccountChanged()
    {
        if (WebCatalog?.Account is null) drafts.Clear();
        RaiseSelectedActions();
        if (IsDetailOpen) ResetDetails();
        if (RefreshCommunityCommand.CanExecute(null)) RefreshCommunityCommand.Execute(null);
    }

    private async Task DeleteSelectedAsync()
    {
        if (WebCatalog is not { } client || SelectedItem is not { } row || !session.Dialogs.ConfirmPublicationRemoval(row.Title))
            return;
        await client.RemovePublicationAsync(row.Id);
        if (SelectedItem?.Id == row.Id) IsDetailOpen = false;
        await RefreshCommunityAsync();
        session.Notify("Решение убрано из каталога.", NotificationKind.Success);
    }

    private void RaiseSelectedActions()
    {
        RaiseDiscussion();
        Raise(nameof(CanDeleteSelected));
        CommandManager.InvalidateRequerySuggested();
        if (IsDetailOpen)
        {
            _ = LoadSelectedAuthorAsync(SelectedItem?.Publication?.AuthorId);
            _ = PrepareInstallAsync();
        }
    }

    private async Task LoadSelectedAuthorAsync(Guid? id)
    {
        if (id is null || WebCatalog is not { } client)
        {
            SelectedAuthorAvatar = null;
            return;
        }

        if (!authors.TryGetValue(id.Value, out var author))
        {
            SelectedAuthorAvatar = null;
            try { author = await client.LoadAuthorAsync(id.Value); }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException)
            {
                return;
            }
            if (author is not null) authors[id.Value] = author;
        }
        if (SelectedItem?.Publication?.AuthorId == id)
            SelectedAuthorAvatar = SolutionCover.Decode(author?.Avatar);
    }

    private void RebuildCatalog()
    {
        var ids = builtIn.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        profiles = [.. published.Where(item => ids.Add(item.Id)), .. builtIn];
        UpdateSources();
        Refresh();
        PublicationsLoaded?.Invoke(published);
    }

    private async Task SaveToLibraryAsync(object? parameter)
    {
        var row = parameter as ProfileRow ?? SelectedItem;
        if (row is null)
            return;

        await session.UpdateAsync(state =>
        {
            var current = state.Profiles.FirstOrDefault(item => SameId(row, item.Profile));
            if (current is not null)
                throw new InvalidOperationException("Решение с этим идентификатором уже есть в библиотеке.");
            return state with
            {
                Profiles = [.. state.Profiles, new InstalledProfile(row.Profile, IsEnabled: false)]
            };
        });
        if (SelectedItem?.Id == row.Id && IsDetailOpen) StatusMessage = "Добавлено в «Мои решения»";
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
                SharesLocalId = saved is not null && saved.Profile.Source != profile.Source,
                Publication = metadata.GetValueOrDefault(profile.Id)
            };
        }).ToArray();
        var featured = rows.Where(row => !row.IsDemo)
            .OrderByDescending(row => row.PublicationDate)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(4).ToArray();
        if (!Featured.SequenceEqual(featured))
        {
            Featured = featured;
            Raise(nameof(Featured));
            Raise(nameof(HasFeatured));
        }
        var after = DateFilterIndex switch
        {
            1 => DateTimeOffset.UtcNow.AddDays(-7),
            2 => DateTimeOffset.UtcNow.AddDays(-30),
            _ => DateTimeOffset.MinValue
        };
        var visible = rows.Where(row => (SelectedCategory == AllCategories || row.CategoryLabel == SelectedCategory)
            && MatchesSource(row)
            && CatalogSearch.Matches(row.Profile, row.Author, query)
            && row.PublicationDate >= after
            && (RatingFilterIndex == 0 || row.Publication is { Votes: > 0 } stats && (RatingFilterIndex == 2 || stats.Likes > stats.Dislikes)));
        items = (OrderIndex switch
        {
            1 => visible.OrderByDescending(row => row.Publication?.Score).ThenByDescending(row => row.Publication?.Votes),
            2 => visible.OrderByDescending(row => row.Publication?.Votes).ThenByDescending(row => row.Publication?.Likes),
            3 => visible.OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase),
            4 => visible.OrderByDescending(row => row.PublicationDate),
            _ => visible.OrderByDescending(row => row.CreationDate).ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
        }).ToArray();
        Raise(nameof(Items));
        Raise(nameof(HasItems));
        Raise(nameof(HasFilters));
        Raise(nameof(FiltersLabel));
        Raise(nameof(ActiveFilters));
        Raise(nameof(EmptyHint));
        Raise(nameof(HasMetadata));
        Raise(nameof(HasExtraFilters));
        selectedItem = items.FirstOrDefault(row => row.Id == previousId)
            ?? (IsDetailOpen ? rows.FirstOrDefault(row => row.Id == previousId) : null);
        if (selectedItem is null)
        {
            IsDetailOpen = false;
            selectedItem = items.FirstOrDefault();
        }
        Raise(nameof(SelectedItem));
        RaiseSelectedActions();
    }

    private void UpdateSources()
    {
        var available = new List<string> { Solutions };
        if (metadata.Values.Any(item => item.IsProjectAuthor))
            available.Add(ProjectAuthor);
        if (profiles.Any(profile => profile.IsVerified && !profile.IsDemo))
            available.Add(Verified);
        if (available.Count > 1 && profiles.Any(profile => !profile.IsVerified && !profile.IsDemo &&
                metadata.GetValueOrDefault(profile.Id)?.IsProjectAuthor != true))
            available.Add(Community);
        if (profiles.Any(profile => profile.IsDemo && profile.ReportUrl is null))
            available.Add(Demo);
        if (profiles.Any(profile => profile.ReportUrl is not null))
            available.Add(References);
        sources = available;
        if (!sources.Contains(selectedSource))
            selectedSource = Solutions;

        Raise(nameof(Sources));
        Raise(nameof(SelectedSource));
        Raise(nameof(HasSourceFilter));
    }

    private bool MatchesSource(ProfileRow row) => SelectedSource switch
    {
        Verified => row.Profile.IsVerified && !row.IsDemo,
        ProjectAuthor => row.IsProjectAuthor,
        Community => !row.IsDemo && !row.Profile.IsVerified && !row.IsProjectAuthor,
        Demo => row.IsDemo && !row.IsReference,
        References => row.IsReference,
        _ => !row.IsReference
    };

    private void ResetFilters()
    {
        Set(ref searchText, string.Empty, nameof(SearchText));
        Set(ref selectedCategory, AllCategories, nameof(SelectedCategory));
        ResetExtraFilters();
    }

    private void ResetExtraFilters()
    {
        Set(ref selectedSource, Solutions, nameof(SelectedSource));
        Set(ref ratingFilterIndex, 0, nameof(RatingFilterIndex));
        Set(ref dateFilterIndex, 0, nameof(DateFilterIndex));
        Refresh();
    }

    private static bool SameId(ProfileRow row, SolutionProfile profile) =>
        string.Equals(row.Id, profile.Id, StringComparison.OrdinalIgnoreCase);
}
