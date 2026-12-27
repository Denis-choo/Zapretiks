using System.Windows.Input;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed partial class CatalogViewModel
{
    private sealed record InstallationReview(UserState State, InstalledProfile[] Choices, ConfigurationPlan Plan,
        string Id, bool Removing, bool Updating, bool Enabled);
    private InstallationReview? review;
    private int reviewId;
    private bool writing;
    private bool checking;
    private string? installNote;
    private string? installationResult;

    public ICommand ApplySolutionCommand { get; private set; } = null!;
    public ICommand RestoreSolutionCommand { get; private set; } = null!;
    public ICommand CheckSolutionCommand { get; private set; } = null!;
    public bool CanSaveOnly => !writing && SelectedItem is { IsInstalled: false, IsReference: false };
    public bool InLibrary => SelectedItem?.IsInstalled == true;
    public bool ShowInstaller => SelectedItem is { IsReference: false, IsDemo: false };
    public bool HasPlan => review is not null;
    public bool ShowRestore => review?.Plan.CanUndo == true && session.State.LastInstall is { UndoStamp: not null } history
        && history.UndoStamp == review.Plan.UndoRevision && history.ChangedId == review.Id;
    public string? InstallNote => installNote;
    public string? InstallationResult => installationResult;
    public string InstallLabel
    {
        get
        {
            if (writing) return "Применяем…";
            if (checking) return "Проверяем…";
            if (review is not { } r) return "Установить";
            var action = r.Removing ? "Отключить" : r.Updating && !r.Enabled ? "Обновить и включить" :
                r.Updating ? "Обновить" : r.Enabled ? "Применить" : "Установить";
            return r.Plan.CanApply && session.OwnsProcess ? action + " и перезапустить" : action;
        }
    }

    public string ChangeSummary
    {
        get
        {
            if (review is not { } r) return "";
            int add = r.Plan.Files.Sum(f => f.Additions.Count), remove = r.Plan.Files.Sum(f => f.Removals.Count);
            if (add + remove == 0) return r.Removing ? "Общие адреса останутся в списках." : "Все нужные адреса уже есть.";
            return ListChangeText.Summary(add, remove);
        }
    }

    public string PlanText => review is null ? "" : string.Join("\n\n",review.Plan.Files
        .Where(f => f.Additions.Count + f.Removals.Count > 0)
        .Select(f => f.FileName + "\n" + string.Join('\n',f.Additions.Select(x => "+ " + x).Concat(f.Removals.Select(x => "− " + x)))));
    public bool HasPlanText => review?.Plan.CanApply == true;

    private void ConfigureInstallation()
    {
        ApplySolutionCommand = session.Command(() => ApplySolutionAsync(false), () =>
            !writing && !checking && session.CanSave && !session.IsRuntimeBusy && review is not null);
        RestoreSolutionCommand = session.Command(() => ApplySolutionAsync(true), () =>
            !writing && !checking && !session.IsRuntimeBusy && ShowRestore);
        CheckSolutionCommand = session.Command(() => PrepareInstallAsync(), () => !writing && !checking);
    }

    private void RefreshInstall()
    {
        foreach (var name in new[] { nameof(ShowInstaller),nameof(InLibrary),nameof(CanSaveOnly),nameof(InstallLabel),
            nameof(HasPlan),nameof(InstallNote),nameof(InstallationResult),nameof(ShowRestore),nameof(ChangeSummary),
            nameof(HasPlanText),nameof(PlanText) }) Raise(name);
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task PrepareInstallAsync()
    {
        if (writing) return;
        var ticket = ++reviewId;
        review = null;
        checking = false;
        installNote = null;
        RefreshInstall();
        if (!IsDetailOpen || !ShowInstaller || SelectedItem is not { } row) return;
        var state = session.State;
        var strategy = state.Settings.StrategyFile;
        var installation = session.Installation;
        checking = true;
        RefreshInstall();
        try
        {
            if (session.SolutionEditor is not { } editor || installation is not { IsValid: true } || strategy is null)
            {
                installNote = "Выберите сборку и стратегию на «Обзоре».";
                return;
            }
            if (row.SharesLocalId)
            {
                installNote = "В библиотеке уже есть другое решение с этим идентификатором.";
                return;
            }
            if (session.ManagedRun is { } run && !StringComparer.OrdinalIgnoreCase.Equals(run.StrategyFile,strategy))
            {
                installNote = "На «Обзоре» выберите запущенную стратегию.";
                return;
            }
            var saved = state.Profiles.FirstOrDefault(x => SameId(row,x.Profile));
            bool updating = saved is not null && !ProfileRow.SameEdition(saved.Profile, row.Profile);
            bool enabled = saved?.IsEnabled == true;
            var baseline = await editor.CreateAsync(installation,strategy,state.Profiles);
            if (ticket != reviewId) return;
            bool removing = enabled && !updating && !baseline.CanApply;
            var choices = state.Profiles.Select(x => SameId(row,x.Profile)
                ? new InstalledProfile(row.Profile,!removing) : x).ToList();
            if (saved is null) choices.Add(new(row.Profile,true));
            var plan = await editor.CreateAsync(installation,strategy,choices);
            if (ticket != reviewId) return;
            var messages = new List<string>();
            if (updating)
                messages.Add(saved!.Profile.Version == row.Version ? "Автор изменил решение, сохранив номер версии." :
                    $"В библиотеке версия {saved.Profile.Version}. В каталоге доступна версия {row.Version}.");
            if (baseline.CanApply && !removing && (saved is null || !enabled || updating || state.Profiles.Count(p => p.IsEnabled) > 1))
                messages.Add("Изменения затронут весь выбранный набор. Проверьте список перед применением.");
            if (plan.CoveredCount > 0 && !removing) messages.Add($"Уже учтено адресов в списках или родительских доменах: {plan.CoveredCount}.");
            if (session.ExternalRunning && plan.CanApply) messages.Add("Внешний zapret потребуется перезапустить вручную.");
            messages.AddRange(plan.Warnings);
            if (plan.BlockedSolutions.Length > 0)
            {
                var names = choices.Where(x => plan.BlockedSolutions.Contains(x.Profile.Id)).Select(x => x.Profile.Name);
                messages.Insert(0,"Нужна проверка совместимости для " + string.Join(", ",names) + ". Измените выбор в «Моих решениях».");
            }
            else if (plan.Revision is not null)
                review = new(state, choices.ToArray(), plan, row.Id, removing, updating, enabled);
            installNote = messages.Count > 0 ? string.Join("\n",messages) : null;
        }
        catch (Exception ex)
        {
            if (ticket == reviewId) installNote = ex is InvalidOperationException ? ex.Message : "Не удалось проверить списки. Повторите проверку.";
        }
        finally
        {
            if (ticket == reviewId) { checking = false; RefreshInstall(); }
        }
    }

    private async Task ApplySolutionAsync(bool undo)
    {
        if (review is not { } checkedPlan || session.SolutionEditor is not { } editor) return;
        ++reviewId;
        writing = true;
        installationResult = null;
        RefreshInstall();
        try
        {
            await session.RunExclusiveAsync(async () =>
            {
                var message = await session.ApplySelectionAsync(editor,checkedPlan.State,
                    undo ? checkedPlan.State.Profiles : checkedPlan.Choices,checkedPlan.Plan,undo,checkedPlan.Id);
                if (SelectedItem?.Id == checkedPlan.Id && IsDetailOpen) installationResult = message;
                else session.Notify(message);
            });
        }
        catch (Exception error)
        {
            session.Report(error);
            if (SelectedItem?.Id == checkedPlan.Id) installationResult = error is InvalidOperationException
                ? error.Message : "Не удалось изменить списки. Проверьте права на папку сборки.";
        }
        finally { writing = false; await PrepareInstallAsync(); }
    }
}
