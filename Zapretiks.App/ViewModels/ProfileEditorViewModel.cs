using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed class ProfileEditorViewModel : ViewModel
{
    public const string LocalSource = "Создано в Zapretiks";
    private string name = "", notes = "", suggestedFilters = "", strategies = "";
    private string? selectedStrategy;
    private string description = "", category = "";
    private readonly string version, author;
    private int revision;
    private string? report;
    private bool checking;
    private Func<SolutionProfile, Task<ConfigurationPlan>>? preview;
    private bool syncing;
    private readonly string profileId;
    private readonly bool editingPublication;
    private readonly string source;
    private string? coverImage;
    private string? coverError;
    private bool isReadingCover;

    public ProfileEditorViewModel(SolutionProfile? original = null, DesktopDialogs? dialogs = null, bool fromPublication = false, bool copy = false,
        string? nickname = null)
    {
        editingPublication = fromPublication;
        OriginalProfile = fromPublication || copy ? null : original;
        source = copy && original?.Source != LocalSource ? "Локальный импорт" : OriginalProfile?.Source ?? LocalSource;
        profileId = copy || original is null ? $"local-{Guid.NewGuid():N}" : original.Id;
        Name = copy && original is not null ? (original.Name.Length <= 91 ? original.Name + " (копия)" : original.Name) : original?.Name ?? "";
        Description = original?.Description ?? "";
        author = original?.Author ?? (string.IsNullOrWhiteSpace(nickname) ? "Пользователь" : nickname);
        version = original?.Version ?? "1.0.0";
        CategoryLabel = original?.Category == ProfileCategory.Games ? "Игры" : "Сервисы";
        Include = new("Обрабатывать", false, dialogs, AddressesChanged);
        Exclude = new("Исключить", true, dialogs, AddressesChanged);
        if (original is not null)
        {
            Include.Text = JoinLines([.. original.IncludeDomains, .. original.IncludeNetworks]);
            Exclude.Text = JoinLines([.. original.ExcludeDomains, .. original.ExcludeNetworks]);
        }
        CompatibleStrategiesText = JoinLines(original?.CompatibleStrategies);
        CompatibilityNotes = original?.CompatibilityNotes ?? "";
        UseFiltersCommand = new UiCommand(_ =>
        {
            var lines = CompatibilityNotes.ReplaceLineEndings("\n").Split('\n').Where(line =>
                !IsFilterNote(line, "Game Filter") && !IsFilterNote(line, "IPSet"));
            var next = string.Join(Environment.NewLine, lines.Append(suggestedFilters)).Trim();
            if (next.Length > 1500) throw new InvalidDataException("Сократите текст условий до 1500 символов.");
            CompatibilityNotes = next;
            Report = null;
            return Task.CompletedTask;
        }, ex => Report = ex.Message, _ => suggestedFilters.Length != 0);
        CheckCommand = new UiCommand(CheckAsync, ex => Report = ex is InvalidDataException or InvalidOperationException
            ? ex.Message : "Не удалось прочитать списки. Проверьте папку zapret.", _ => !checking && preview is not null && !IsBusy);
        UseStrategyCommand = new UiCommand(_ =>
        {
            CompatibleStrategiesText = selectedStrategy ?? "";
            return Task.CompletedTask;
        }, ex => Report = ex.Message, _ => selectedStrategy is not null);
        ClearStrategiesCommand = new UiCommand(_ =>
        {
            CompatibleStrategiesText = "";
            return Task.CompletedTask;
        }, ex => Report = ex.Message);
        coverImage = original?.CoverImage;
        ChooseCoverCommand = new UiCommand(async _ =>
        {
            if (dialogs?.ChooseCover() is not { } path)
                return;
            CoverError = null;
            SetCoverBusy(true);
            try
            {
                SetCover(await SolutionCover.ReadFileAsync(path));
            }
            finally
            {
                SetCoverBusy(false);
            }
        }, error => CoverError = error is InvalidDataException ? error.Message : "Не удалось открыть файл обложки.",
            _ => dialogs is not null && !IsReadingCover);
        RemoveCoverCommand = new UiCommand(_ =>
        {
            SetCover(null);
            CoverError = null;
            return Task.CompletedTask;
        }, _ => CoverError = "Не удалось убрать обложку.", _ => HasCover && !IsReadingCover);
    }

    public SolutionProfile? OriginalProfile { get; }
    public bool IsNew => OriginalProfile is null;
    public int ConvertedUrlCount { get; private set; }
    public string Title => IsNew && source == "Локальный импорт" ? "Личная копия" : IsNew && !editingPublication ? "Новое решение" : "Изменить решение";
    public string Name { get => name; set { if (Set(ref name, value)) { Raise(nameof(CardTitle)); InvalidateReport(); } } }
    public string CardTitle => string.IsNullOrWhiteSpace(Name) ? "Название решения" : Name.Trim();
    public string Description { get => description; set { if (Set(ref description, value)) InvalidateReport(); } }
    // Existing solutions can still contain the old filter labels.
    private static bool IsFilterNote(string line, string name) =>
        line.StartsWith(name + " — ", StringComparison.Ordinal) ||
        (line.StartsWith(name + " (", StringComparison.Ordinal) && line.EndsWith(')'));

    public string CategoryLabel { get => category; set { if (Set(ref category, value)) InvalidateReport(); } }
    public AddressListEditor Include { get; }
    public AddressListEditor Exclude { get; }
    public string IncludeDomainsText { get => Include.Text; set => Include.Text = value; }
    public string CompatibleStrategiesText
    {
        get => strategies;
        set
        {
            if (!Set(ref strategies, value)) return;
            syncing = true;
            try
            {
                var names = Lines(strategies);
                foreach (var row in Strategies) row.Selected = names.Contains(row.Name, StringComparer.OrdinalIgnoreCase);
            }
            finally { syncing = false; }
            Raise(nameof(StrategySummary));
            InvalidateReport();
        }
    }
    public string CompatibilityNotes { get => notes; set { if (Set(ref notes, value)) InvalidateReport(); } }
    public string StrategySummary => Lines(strategies).Length is 0 ? "Любая стратегия" : $"Выбрано стратегий: {Lines(strategies).Length}";
    public StrategyChoice[] Strategies { get; private set; } = [];
    public bool IsBusy => IsReadingCover || Include.Importing || Exclude.Importing;
    public string? Report { get => report; private set => Set(ref report, value); }
    public string CheckLabel => checking ? "Проверяем…" : "Проверить с выбранными";
    public ICommand CheckCommand { get; }
    public ICommand UseFiltersCommand { get; }
    public ICommand UseStrategyCommand { get; }
    public ICommand ClearStrategiesCommand { get; }
    public string SuggestedFilters => suggestedFilters;
    public string? Conflict
    {
        get
        {
            if (Include.Error is not null || Exclude.Error is not null) return null;
            var excluded = Exclude.Domains.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var host = Include.Domains.FirstOrDefault(domain =>
            {
                for (var current = domain; current.Contains('.'); current = current[(current.IndexOf('.') + 1)..])
                    if (excluded.Contains(current)) return true;
                return false;
            });
            var overlap = host ?? Include.Networks.Intersect(Exclude.Networks).FirstOrDefault();
            return overlap is null ? null : $"«{overlap}» попадает и в исключения. Для правил с обоими списками исключение важнее.";
        }
    }

    public string Contents
    {
        get
        {
            if (Include.Error is { } inc) return "Обрабатывать. " + inc;
            if (Exclude.Error is { } exc) return "Исключить. " + exc;
            var groups = new (string File, string[] Data)[]
            {
                ("list-general-user.txt", Include.Domains), ("list-exclude-user.txt", Exclude.Domains),
                ("ipset-all.txt", Include.Networks), ("ipset-exclude-user.txt", Exclude.Networks)
            };
            return string.Join(Environment.NewLine + Environment.NewLine, groups.Select(group =>
                $"{group.File}  ({group.Data.Length})" + (group.Data.Length > 0 ? Environment.NewLine + JoinLines(group.Data) : "")));
        }
    }

    public IReadOnlyList<string> Categories { get; } = ["Сервисы", "Игры"];
    public ICommand ChooseCoverCommand { get; }
    public ICommand RemoveCoverCommand { get; }
    public bool IsReadingCover => isReadingCover;
    public string? CoverError { get => coverError; private set => Set(ref coverError, value); }
    public BitmapSource? Cover => SolutionCover.Decode(coverImage);
    public bool HasCover => coverImage is not null;
    public string ChooseCoverLabel => IsReadingCover ? "Загружаем…" : HasCover ? "Заменить обложку" : "Выбрать обложку";

    public static bool CanEdit(SolutionProfile profile) => !profile.IsVerified &&
        profile.Source is LocalSource or "Локальный импорт";

    public SolutionProfile Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("Введите название решения.");

        var category = CategoryLabel switch
        {
            "Игры" => ProfileCategory.Games,
            "Сервисы" => ProfileCategory.Services,
            _ => throw new InvalidDataException("Выберите категорию «Игры» или «Сервисы».")
        };

        Include.Validate();
        Exclude.Validate();
        if (Include.Domains.Length + Include.Networks.Length + Exclude.Domains.Length + Exclude.Networks.Length == 0)
            throw new InvalidDataException("Добавьте хотя бы один адрес или исключение.");
        var compatible = Lines(CompatibleStrategiesText).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (compatible.Length > 40 || compatible.Any(file => !ProfileValidation.IsStrategyFileName(file)))
            throw new InvalidDataException("В разделе «Условия» укажите до 40 имён файлов general*.bat.");

        var profile = new SolutionProfile
        {
            SchemaVersion = OriginalProfile?.SchemaVersion ?? 1,
            Id = profileId,
            Name = Name,
            Description = string.IsNullOrWhiteSpace(Description) ? $"Локальное решение «{Name.Trim()}»." : Description,
            Author = author,
            Version = version,
            Source = source,
            Category = category,
            UpdatedAt = DateOnly.FromDateTime(DateTime.Now),
            IsVerified = false,
            IsDemo = OriginalProfile?.IsDemo ?? false,
            IncludeDomains = Include.Domains,
            ExcludeDomains = Exclude.Domains,
            IncludeNetworks = Include.Networks,
            ExcludeNetworks = Exclude.Networks,
            CompatibleStrategies = compatible,
            CompatibilityNotes = CompatibilityNotes,
            CoverImage = coverImage
        };
        var normalized = ProfileValidation.Normalize(profile);
        ConvertedUrlCount = Include.UrlCount + Exclude.UrlCount;
        return normalized;
    }

    private void SetCover(string? value)
    {
        coverImage = value;
        InvalidateReport();
        Raise(nameof(Cover));
        Raise(nameof(HasCover));
        Raise(nameof(ChooseCoverLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetCoverBusy(bool value)
    {
        if (Set(ref isReadingCover, value, nameof(IsReadingCover)))
        {
            Raise(nameof(ChooseCoverLabel));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static string JoinLines(string[]? values) => values is null ? "" : string.Join(Environment.NewLine, values);

    private static string[] Lines(string value) => value.Split(['\r', '\n'],
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public void Configure(IEnumerable<string> files, string? current, string filters,
        Func<SolutionProfile, Task<ConfigurationPlan>>? check)
    {
        preview = check;
        suggestedFilters = filters;
        selectedStrategy = current;
        var selected = Lines(CompatibleStrategiesText);
        Strategies = files.Concat(selected).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(file => new StrategyChoice(file, selected.Contains(file, StringComparer.OrdinalIgnoreCase), UpdateStrategies)).ToArray();
    }

    private void UpdateStrategies()
    {
        if (syncing) return;
        var extra = Lines(strategies).Except(Strategies.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        CompatibleStrategiesText = string.Join(Environment.NewLine, Strategies.Where(row => row.Selected).Select(row => row.Name).Concat(extra));
    }

    private void InvalidateReport()
    {
        revision++;
        Report = null;
    }

    private void AddressesChanged()
    {
        InvalidateReport();
        Raise(nameof(Contents));
        Raise(nameof(Conflict));
        Raise(nameof(IsBusy));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task CheckAsync(object? parameter)
    {
        if (preview is null) return;
        var profile = Validate();
        var requested = revision;
        checking = true;
        Report = null;
        Raise(nameof(CheckLabel));
        try
        {
            var result = await preview(profile);
            if (revision != requested) return;
            var counts = $"Добавится {result.Files.Sum(f => f.Additions.Count)}, уберётся {result.Files.Sum(f => f.Removals.Count)}.";
            Report = string.Join(Environment.NewLine, result.Warnings.Prepend(counts));
        }
        finally
        {
            checking = false;
            Raise(nameof(CheckLabel));
        }
    }
}

internal sealed class StrategyChoice(string name, bool selected, Action changed) : ViewModel
{
    private bool enabled = selected;
    public string Name { get; } = name;
    public bool Selected { get => enabled; set { if (Set(ref enabled, value)) changed(); } }
}
