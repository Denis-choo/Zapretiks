using System.Text;
using System.IO;
using System.Net.Http;
using System.Windows.Input;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal sealed class LibraryViewModel : ViewModel
{
    private readonly Session session;
    private readonly IProfileTransfer transfer;
    private readonly IConfigurationPreview preview;
    private readonly ICommunityCatalog? community;
    private IReadOnlyList<ProfileRow> items = [];
    private ProfileRow? selectedItem;
    private IReadOnlyList<SolutionProfile> catalogEditions = [];
    private string? statusMessage;
    private string previewText = string.Empty;
    private ConfigurationPlan? previewPlan;
    private InstalledProfile[]? observedProfiles;
    private ZapretInstallation? observedInstallation;
    private string? observedStrategy;
    private ProfileEditorViewModel? editor;
    private string? editorError;
    private bool isSaving;
    private bool previewRequested;
    private string? previewOriginId;
    private bool workingWithFiles;
    private string? submissionMessage;
    private bool isSubmitting;
    private bool isRefreshingSubmissions;
    private Dictionary<string, AuthorSubmission> submissions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SolutionProfile> lastSent = new(StringComparer.OrdinalIgnoreCase);
    private bool alreadySent;
    private int accountVersion;
    private bool hasSubmissionList;
    private string? submissionRefreshNotice;

    public LibraryViewModel(Session session, IProfileTransfer transfer, IConfigurationPreview preview, ICommand openCatalog)
        : this(session, transfer, preview, openCatalog, null) { }

    public LibraryViewModel(Session session, IProfileTransfer transfer, IConfigurationPreview preview, ICommand openCatalog,
        ICommunityCatalog? community)
    {
        this.session = session;
        this.transfer = transfer;
        this.preview = preview;
        this.community = community;
        OpenCatalogCommand = openCatalog;
        ToggleCommand = session.Command(parameter => ChangeProfileAsync(parameter, remove: false), CanChange);
        RemoveCommand = session.Command(parameter => ChangeProfileAsync(parameter, remove: true), CanChange);
        ImportCommand = session.Command(ImportAsync, () => session.CanSave && IsBrowsing);
        ExportCommand = session.Command(ExportAsync, parameter => IsBrowsing && (parameter is ProfileRow || SelectedItem is not null));
        PrepareCommand = session.Command(PrepareAsync, () => IsBrowsing && !workingWithFiles);
        ReviewChangesCommand = session.Command(async () =>
        {
            previewOriginId = SelectedItem?.Id;
            previewRequested = true;
            SelectedItem = null;
            Raise(nameof(ShowPreview));
            await PrepareAsync();
        }, () => IsBrowsing && !workingWithFiles && (HasItems || HasConnectedInstallation));
        ClosePreviewCommand = session.Command(() =>
        {
            previewRequested = false;
            SelectedItem = Items.FirstOrDefault(item => item.Id == previewOriginId) ?? Items.FirstOrDefault();
            previewOriginId = null;
            StatusMessage = null;
            Raise(nameof(ShowPreview));
            return Task.CompletedTask;
        }, () => IsBrowsing && !workingWithFiles);
        ApplyCommand = session.Command(() => WriteChangesAsync(undo: false), () =>
            CanWrite && PreviewPlan?.CanApply == true);
        UndoCommand = session.Command(() => WriteChangesAsync(undo: true), () =>
            CanWrite && PreviewPlan?.CanUndo == true);
        CopyPreviewCommand = session.Action(() =>
        {
            if (PreviewPlan is null)
                return;
            System.Windows.Clipboard.SetText(PreviewText);
            StatusMessage = "Отчёт скопирован.";
        });
        CreateCommand = session.Command(() => OpenEditor(new ProfileEditorViewModel(dialogs: session.Dialogs,
            nickname: (community as CommunityCatalogClient)?.Account?.Nickname)),
            () => session.CanSave && IsBrowsing);
        EditCommand = session.Command(() => OpenEditor(new ProfileEditorViewModel(SelectedItem!.Profile, session.Dialogs)),
            () => session.CanSave && IsBrowsing && CanEditSelected);
        DuplicateCommand = session.Command(() => OpenEditor(new ProfileEditorViewModel(SelectedItem!.Profile, session.Dialogs, copy: true)),
            () => session.CanSave && IsBrowsing && SelectedItem is { IsDemo: false });
        SubmitCommand = session.Command(SubmitAsync, () => IsBrowsing && ShowSubmitAction && !isRefreshingSubmissions && !isSubmitting);
        RefreshSubmissionsCommand = session.Command(RefreshSubmissionsAsync, () =>
            community?.CanSubmit == true && !isRefreshingSubmissions && !isSubmitting);
        SaveEditorCommand = session.Command(SaveEditorAsync, () => Editor is { IsBusy: false } && !IsSaving);
        CancelEditorCommand = session.Command(CancelEditorAsync, () => Editor is { IsBusy: false } && !IsSaving);
        session.Changed += Refresh;
    }

    public IReadOnlyList<ProfileRow> Items => items;
    public bool HasItems => Items.Count > 0;
    public ICommand? OpenAccountCommand { get; set; }

    public Task EditPublicationAsync(CatalogOwnPublication publication)
    {
        var existing = Items.FirstOrDefault(item => SameId(item.Id, publication.LocalId));
        if (existing is not null && !ProfileEditorViewModel.CanEdit(existing.Profile))
            throw new InvalidOperationException("С этим идентификатором в библиотеке уже есть другое решение.");
        var source = existing?.Profile ?? publication.Solution with { Id = publication.LocalId, Source = ProfileEditorViewModel.LocalSource };
        return OpenEditor(new ProfileEditorViewModel(source, session.Dialogs, fromPublication: existing is null));
    }

    public void AccountChanged()
    {
        accountVersion++;
        submissions.Clear();
        lastSent.Clear();
        hasSubmissionList = false;
        SubmissionRefreshNotice = null;
        UpdateSubmissionSelection();
        RefreshSubmissionsWhenOpened();
    }
    public void SetCatalogEditions(IReadOnlyList<SolutionProfile> editions)
    {
        catalogEditions = editions;
        Raise(nameof(PublicationLink));
    }

    public string? PublicationLink
    {
        get
        {
            if (SelectedItem is not { IsCommunityPublication: true } saved ||
                catalogEditions.FirstOrDefault(row => SameId(row.Id, saved.Id)) is not { } latest)
                return null;
            return ProfileRow.SameEdition(saved.Profile, latest) ? "Открыть в каталоге" : "Посмотреть обновление";
        }
    }

    public void RememberPublications(IReadOnlyList<CatalogOwnPublication> rows)
    {
        lastSent.Clear();
        foreach (var row in rows)
            lastSent[row.LocalId] = row.Solution;
        RaiseSubmissionStatus();
    }

    private bool MatchesLastSubmission()
    {
        if (SelectedSubmission is null || SelectedItem is not { Profile: var local } ||
            !lastSent.TryGetValue(local.Id, out var remote))
            return false;
        // The server assigns the public ID, author, source and date. Compare the editable content.
        return local.Name == remote.Name && local.Description == remote.Description &&
            local.Version == remote.Version && local.Category == remote.Category &&
            local.CompatibilityNotes == remote.CompatibilityNotes && local.CoverImage == remote.CoverImage &&
            local.IncludeDomains.SequenceEqual(remote.IncludeDomains) && local.ExcludeDomains.SequenceEqual(remote.ExcludeDomains) &&
            local.IncludeNetworks.SequenceEqual(remote.IncludeNetworks) && local.ExcludeNetworks.SequenceEqual(remote.ExcludeNetworks) &&
            local.CompatibleStrategies.SequenceEqual(remote.CompatibleStrategies);
    }

    public bool HasSelectedProfile => SelectedItem is not null;
    public bool ShowPreview => SelectedItem is null && (HasItems || previewRequested && HasConnectedInstallation);
    private bool CanWrite => preview is IConfigurationEditor && IsBrowsing && !workingWithFiles && HasConnectedInstallation;
    public int CalculationProfileCount => Items.Count(item => item.IsEnabled && !item.IsDemo);
    public string CalculationSelectionHint => CalculationProfileCount == 0
        ? "Решения не выбраны."
        : $"Выбрано решений: {CalculationProfileCount}.";
    public bool HasConnectedInstallation => session.Installation is { IsValid: true };
    public ProfileRow? SelectedItem
    {
        get => selectedItem;
        set
        {
            if (IsBrowsing && Set(ref selectedItem, value))
            {
                previewRequested = value is null;
                Raise(nameof(PublicationLink));
                StatusMessage = null;
                Raise(nameof(CanEditSelected));
                UpdateSubmissionSelection();
                Raise(nameof(HasSelectedProfile));
                Raise(nameof(ShowPreview));
            }
        }
    }
    public ProfileEditorViewModel? Editor { get => editor; private set => Set(ref editor, value); }
    public bool IsEditing => Editor is not null;
    public bool IsBrowsing => !IsEditing;
    public bool CanEditSelected => SelectedItem is { } row && ProfileEditorViewModel.CanEdit(row.Profile);
    public bool CanSubmitSelected => community?.CanSubmit == true && IsOwnSolution;
    public bool NeedsAuthorAccess => community is { CanSubmit: false } && IsOwnSolution;
    public bool ShowPublication => CanSubmitSelected || NeedsAuthorAccess;
    public bool ShowSubmitAction => CanSubmitSelected && !alreadySent;
    public bool ShowRefreshStatus => CanSubmitSelected && alreadySent;
    public bool ShowRefreshIcon => ShowSubmitAction && (SelectedSubmission is not null || SubmissionRefreshNotice is not null);
    public string SubmitLabel => LatestSubmissionStatus switch
    {
        _ when isSubmitting => "Публикуем…",
        SubmissionStatus.Approved => "Опубликовать изменения",
        SubmissionStatus.Rejected => "Отправить повторно",
        _ => "Опубликовать"
    };
    private bool IsOwnSolution => SelectedItem?.Profile is
        { Source: ProfileEditorViewModel.LocalSource, IsDemo: false, IsVerified: false, ReportUrl: null } profile
        && CommunityPublication.HasAddresses(profile);
    public string? SubmissionMessage { get => submissionMessage; private set => Set(ref submissionMessage, value); }
    public string? SubmissionRefreshNotice
    {
        get => submissionRefreshNotice;
        private set => Set(ref submissionRefreshNotice, value);
    }
    private AuthorSubmission? SelectedSubmission => SelectedItem is { } row ? submissions.GetValueOrDefault(row.Id) : null;
    public SubmissionStatus? LatestSubmissionStatus => SelectedSubmission?.Status;
    public string? RejectionReason => SelectedSubmission?.RejectionReason;
    public string SubmissionStatusText => LatestSubmissionStatus switch
    {
        SubmissionStatus.Pending => "На проверке",
        SubmissionStatus.Approved when SelectedItem is { } item && lastSent.ContainsKey(item.Id) && !alreadySent => "Есть правки",
        SubmissionStatus.Approved => "Опубликовано",
        SubmissionStatus.Rejected => "Отклонено",
        _ when NeedsAuthorAccess => "Вход не выполнен",
        _ when isRefreshingSubmissions => "Проверяем статус…",
        _ when hasSubmissionList => "Черновик",
        _ => "Статус недоступен"
    };
    public string? EditorError { get => editorError; private set => Set(ref editorError, value); }
    public bool IsSaving { get => isSaving; private set { if (Set(ref isSaving, value)) Raise(nameof(IsEditorEnabled)); } }
    public bool IsEditorEnabled => !IsSaving;
    public string? StatusMessage { get => statusMessage; private set => Set(ref statusMessage, value); }
    public string PreviewText { get => previewText; private set => Set(ref previewText, value); }
    public ConfigurationPlan? PreviewPlan
    {
        get => previewPlan;
        private set
        {
            if (Set(ref previewPlan, value))
            {
                Raise(nameof(PreviewSummary));
                Raise(nameof(PreviewChanges));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public string ApplyLabel => session.OwnsProcess ? "Применить и перезапустить" : "Применить изменения";
    public string UndoLabel => session.OwnsProcess ? "Отменить и перезапустить" : "Вернуть как было";

    public string PreviewSummary
    {
        get
        {
            if (PreviewPlan is not { Files.Count: > 0 } plan)
                return string.Empty;
            var additions = plan.Files.Sum(file => file.Additions.Count);
            var removals = plan.Files.Sum(file => file.Removals.Count);
            return ListChangeText.Summary(additions, removals);
        }
    }
    public IReadOnlyList<PreviewChangeGroup> PreviewChanges => PreviewPlan?.Files
        .Where(file => file.Additions.Count + file.Removals.Count > 0)
        .Select(file => new PreviewChangeGroup(file.FileName switch
        {
            "list-general-user.txt" => "Сайты",
            "list-exclude-user.txt" => "Исключения сайтов",
            "ipset-all.txt" => "IP-адреса и подсети",
            "ipset-exclude-user.txt" => "Исключения IP",
            _ => "Другие адреса"
        }, file.Additions, file.Removals))
        .ToArray() ?? [];
    public ICommand CopyPreviewCommand { get; }
    public ICommand ChooseFolderCommand => session.ChooseFolderCommand;
    public ICommand ToggleCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand PrepareCommand { get; }
    public ICommand ReviewChangesCommand { get; }
    public ICommand ClosePreviewCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand OpenCatalogCommand { get; }
    public ICommand CreateCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DuplicateCommand { get; }
    public ICommand RefreshSubmissionsCommand { get; }
    public ICommand SubmitCommand { get; }
    public ICommand SaveEditorCommand { get; }
    public ICommand CancelEditorCommand { get; }

    private bool CanChange(object? parameter) => session.CanSave && IsBrowsing && (parameter is ProfileRow || SelectedItem is not null);

    public void RefreshSubmissionsWhenOpened()
    {
        if (RefreshSubmissionsCommand.CanExecute(null))
            RefreshSubmissionsCommand.Execute(null);
    }

    private async Task RefreshSubmissionsAsync()
    {
        if (community?.CanSubmit != true || isRefreshingSubmissions)
            return;
        isRefreshingSubmissions = true;
        SubmissionMessage = null;
        var version = accountVersion;
        SubmissionRefreshNotice = null;
        RaiseSubmissionStatus();
        try
        {
            var rows = await community.LoadMySubmissionsAsync();
            if (version != accountVersion) return;
            submissions = rows.ToDictionary(row => row.LocalId, StringComparer.OrdinalIgnoreCase);
            hasSubmissionList = true;
            SubmissionRefreshNotice = null;
        }
        catch (UnauthorizedAccessException)
        {
            if (version != accountVersion) return;
            submissions.Clear();
            hasSubmissionList = false;
            SubmissionRefreshNotice = "Доступ к публикациям истёк. Войдите в аккаунт снова.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
        {
            if (version != accountVersion) return;
            SubmissionRefreshNotice = !hasSubmissionList && submissions.Count == 0
                ? "Не удалось загрузить статус. Попробуйте обновить его."
                : "Сервер недоступен. Показан последний полученный статус.";
        }
        finally
        {
            isRefreshingSubmissions = false;
            RaiseSubmissionStatus();
            if (version != accountVersion) RefreshSubmissionsWhenOpened();
        }
    }

    public event Action? Published;

    private async Task SubmitAsync()
    {
        if (community is null || !ShowSubmitAction || SelectedItem is not { Profile: var profile }) return;
        isSubmitting = true;
        var version = accountVersion;
        StatusMessage = null;
        SubmissionMessage = null;
        RaiseSubmissionStatus();
        string message;
        try
        {
            var status = await community.SubmitAsync(profile);
            if (version != accountVersion) return;
            submissions[profile.Id] = new(profile.Id, status, null);
            lastSent[profile.Id] = profile;
            if (status == SubmissionStatus.Approved) Published?.Invoke();
            await RefreshSubmissionsAsync();
            message = submissions.GetValueOrDefault(profile.Id)?.Status switch
            {
                SubmissionStatus.Pending => "Решение отправлено на проверку.",
                SubmissionStatus.Approved => "Решение опубликовано.",
                SubmissionStatus.Rejected => "Исправьте решение и отправьте его ещё раз.",
                _ => "Обновите статус решения."
            };
        }
        catch (Exception error)
        {
            message = error switch
            {
                UnauthorizedAccessException => "Доступ к публикациям истёк. Войдите в аккаунт снова.",
                InvalidDataException or InvalidOperationException => error.Message,
                _ => "Не удалось отправить решение. Проверьте соединение с сервером и попробуйте ещё раз."
            };
        }
        finally
        {
            isSubmitting = false;
            RaiseSubmissionStatus();
        }

        if (version != accountVersion) return;
        if (SelectedItem?.Profile != profile)
            session.Notify($"«{profile.Name}». {message}");
        else
            SubmissionMessage = message;
    }

    private void UpdateSubmissionSelection()
    {
        SubmissionMessage = null;
        Raise(nameof(CanSubmitSelected));
        Raise(nameof(NeedsAuthorAccess));
        Raise(nameof(ShowPublication));
        RaiseSubmissionStatus();
    }

    private void RaiseSubmissionStatus()
    {
        alreadySent = MatchesLastSubmission();
        Raise(nameof(SubmissionStatusText));
        Raise(nameof(SubmitLabel));
        Raise(nameof(ShowSubmitAction));
        Raise(nameof(ShowRefreshStatus));
        Raise(nameof(ShowRefreshIcon));
        Raise(nameof(LatestSubmissionStatus));
        Raise(nameof(RejectionReason));
        CommandManager.InvalidateRequerySuggested();
    }

    private Task OpenEditor(ProfileEditorViewModel draft)
    {
        EditorError = null;
        draft.Configure(session.Installation?.Strategies.Select(strategy => strategy.FileName) ?? [],
            session.State.Settings.StrategyFile, session.Filters.Recommendation,
            HasConnectedInstallation ? PreviewDraftAsync : null);
        Editor = draft;
        RaiseEditingState();
        return Task.CompletedTask;
    }

    private async Task<ConfigurationPlan> PreviewDraftAsync(SolutionProfile draft)
    {
        var installation = session.Installation;
        var state = session.State;
        var combined = state.Profiles.Where(item => !SameId(item.Profile.Id, draft.Id)).Append(new(draft, true));
        var plan = await preview.CreateAsync(installation, state.Settings.StrategyFile, combined);
        if (session.State != state || installation != session.Installation)
            throw new InvalidOperationException("Настройки изменились. Повторите проверку.");
        return plan;
    }

    private Task CancelEditorAsync()
    {
        Editor = null;
        EditorError = null;
        RaiseEditingState();
        return Task.CompletedTask;
    }

    private async Task SaveEditorAsync()
    {
        var draft = Editor;
        if (draft is null)
            return;

        EditorError = null;
        IsSaving = true;
        try
        {
            var profile = draft.Validate();
            await session.UpdateAsync(state =>
            {
                if (draft.OriginalProfile is null)
                {
                    if (state.Profiles.Any(item => SameId(item.Profile.Id, profile.Id)))
                        throw new InvalidOperationException("Такое решение уже есть в библиотеке.");
                    return state with { Profiles = [.. state.Profiles, new InstalledProfile(profile, IsEnabled: false)] };
                }

                var existing = state.Profiles.FirstOrDefault(item => SameId(item.Profile.Id, draft.OriginalProfile.Id));
                if (existing is null || existing.Profile != draft.OriginalProfile || !ProfileEditorViewModel.CanEdit(existing.Profile))
                    throw new InvalidOperationException("Решение изменилось во время редактирования. Скопируйте введённые данные и откройте решение заново.");

                return state with
                {
                    Profiles = state.Profiles.Select(item => SameId(item.Profile.Id, profile.Id)
                        ? item with { Profile = profile } : item).ToArray()
                };
            });
            Editor = null;
            SelectedItem = Items.First(item => SameId(item.Id, profile.Id));
            StatusMessage = draft.ConvertedUrlCount > 0
                ? $"Из ссылок сохранены только адреса сайтов ({draft.ConvertedUrlCount})."
                : null;
            RaiseEditingState();
        }
        catch (Exception error)
        {
            EditorError = error switch
            {
                InvalidDataException or InvalidOperationException or ArgumentException => error.Message,
                UnauthorizedAccessException => "Не удалось сохранить решение. Проверьте доступ к папке данных.",
                IOException => "Не удалось сохранить решение. Проверьте доступность папки данных и попробуйте ещё раз.",
                _ => "Не удалось сохранить решение. Подробности есть в журнале приложения."
            };
            if (error is not (InvalidDataException or InvalidOperationException or ArgumentException))
                session.Report(error);
        }
        finally
        {
            IsSaving = false;
        }
    }

    private void RaiseEditingState()
    {
        Raise(nameof(IsEditing));
        Raise(nameof(IsBrowsing));
        Raise(nameof(CanEditSelected));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task ChangeProfileAsync(object? parameter, bool remove)
    {
        var row = parameter as ProfileRow ?? SelectedItem;
        if (row is null)
            return;

        await session.UpdateAsync(state => state with
        {
            Profiles = remove
                ? state.Profiles.Where(item => !SameId(row.Id, item.Profile.Id)).ToArray()
                : state.Profiles.Select(item => SameId(row.Id, item.Profile.Id)
                    ? item with { IsEnabled = !item.IsEnabled } : item).ToArray()
        });
        if (remove && !row.IsDemo && HasConnectedInstallation)
        {
            previewRequested = true;
            SelectedItem = null;
            Raise(nameof(ShowPreview));
            await PrepareAsync();
        }
        StatusMessage = remove ? $"Решение «{row.Title}» удалено из библиотеки."
            : row.IsEnabled ? "Выбор снят. Чтобы удалить адреса, примените изменения."
            : null;
    }

    private async Task ImportAsync()
    {
        var path = session.Dialogs.ImportProfile();
        if (path is null)
            return;
        var profile = await transfer.ImportAsync(path);
        await session.UpdateAsync(state =>
        {
            if (state.Profiles.Any(item => SameId(profile.Id, item.Profile.Id)))
                throw new InvalidOperationException("Решение с таким идентификатором уже есть в библиотеке.");
            return state with { Profiles = [.. state.Profiles, new InstalledProfile(profile, IsEnabled: false)] };
        });
        SelectedItem = Items.First(item => SameId(item.Id, profile.Id));
        StatusMessage = $"Решение «{profile.Name}» импортировано.";
    }

    private async Task ExportAsync(object? parameter)
    {
        var row = parameter as ProfileRow ?? SelectedItem;
        if (row is null)
            return;
        var path = session.Dialogs.ExportProfile();
        if (path is null)
            return;
        await transfer.ExportAsync(path, row.Profile);
        StatusMessage = $"Решение «{row.Title}» экспортировано.";
    }

    private async Task PrepareAsync()
    {
        if (workingWithFiles) return;
        workingWithFiles = true;
        try
        {
            PreviewPlan = null;
            StatusMessage = "Проверяем списки…";
            await RefreshPlanAsync();
            StatusMessage = null;
        }
        finally
        {
            workingWithFiles = false;
            if (PreviewPlan is null) StatusMessage = null;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task WriteChangesAsync(bool undo)
    {
        if (preview is not IConfigurationEditor writer || PreviewPlan is not { } reviewed || !CanWrite)
            return;
        workingWithFiles = true;
        StatusMessage = undo ? "Восстанавливаем списки…" : "Записываем изменения…";
        try
        {
            await session.RunExclusiveAsync(async () =>
            {
                if (!ReferenceEquals(PreviewPlan, reviewed) || session.Installation is not { IsValid: true } installation)
                    throw new InvalidOperationException("Параметры изменились. Проверьте списки ещё раз.");
                StatusMessage = await session.ApplySelectionAsync(writer, session.State, session.State.Profiles, reviewed, undo);
                PreviewPlan = null;
                await RefreshPlanAsync();
            });
        }
        catch
        {
            PreviewPlan = null;
            StatusMessage = "Обновите список изменений перед следующей операцией.";
            throw;
        }
        finally
        {
            workingWithFiles = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task RefreshPlanAsync()
    {
        var state = session.State;
        var installation = session.Installation;
        var plan = await preview.CreateAsync(installation, state.Settings.StrategyFile, state.Profiles);
        if (session.State.Profiles != state.Profiles || installation != session.Installation
            || state.Settings.StrategyFile != session.State.Settings.StrategyFile)
            return;

        var text = new StringBuilder();
        foreach (var file in plan.Files)
        {
            text.AppendLine(file.FileName);
            text.AppendLine(file.Exists ? $"Записей сейчас: {file.ExistingCount}. Предложено: {file.Additions.Count}."
                : $"Файл отсутствует. Предложено записей: {file.Additions.Count}.");
            foreach (var entry in file.Additions)
                text.AppendLine($"+ {entry}");
            foreach (var entry in file.Removals)
                text.AppendLine($"− {entry}");
            text.AppendLine();
        }
        foreach (var warning in plan.Warnings)
            text.AppendLine(warning);
        PreviewText = text.Length == 0 ? "Для текущего набора изменений нет." : text.ToString().TrimEnd();
        PreviewPlan = plan;
    }

    private void Refresh()
    {
        var state = session.State;
        if (observedProfiles != state.Profiles)
        {
            var previousId = SelectedItem?.Id;
            var preservePreview = previewRequested;
            items = state.Profiles.Select(item => new ProfileRow(item.Profile, IsInstalled: true, item.IsEnabled)).ToArray();
            Raise(nameof(Items));
            Raise(nameof(HasItems));
            selectedItem = items.FirstOrDefault(row => row.Id == previousId)
                ?? (preservePreview ? null : items.FirstOrDefault());
            previewRequested = preservePreview;
            Raise(nameof(SelectedItem));
            Raise(nameof(PublicationLink));
            Raise(nameof(CanEditSelected));
            UpdateSubmissionSelection();
            Raise(nameof(HasSelectedProfile));
            Raise(nameof(ShowPreview));
            Raise(nameof(CalculationProfileCount));
            Raise(nameof(CalculationSelectionHint));
        }
        if (observedProfiles != state.Profiles || observedInstallation != session.Installation
            || observedStrategy != state.Settings.StrategyFile)
        {
            PreviewText = string.Empty;
            PreviewPlan = null;
            StatusMessage = null;
        }
        Raise(nameof(HasConnectedInstallation));
        Raise(nameof(ApplyLabel));
        Raise(nameof(UndoLabel));
        Raise(nameof(ShowPreview));
        observedProfiles = state.Profiles;
        observedInstallation = session.Installation;
        observedStrategy = state.Settings.StrategyFile;
    }

    private static bool SameId(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}

internal sealed record PreviewChangeGroup(string Label, IReadOnlyList<string> Additions, IReadOnlyList<string> Removals)
{
    public string Lines
    {
        get
        {
            const int shownPerKind = 6;
            var sample = Additions.Take(shownPerKind).Select(address => $"+ {address}")
                .Concat(Removals.Take(shownPerKind).Select(address => $"− {address}"));
            var remaining = Math.Max(0, Additions.Count - shownPerKind) + Math.Max(0, Removals.Count - shownPerKind);
            return string.Join(Environment.NewLine, remaining > 0 ? sample.Append($"Ещё записей в отчёте: {remaining}") : sample);
        }
    }
}
