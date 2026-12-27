using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed partial class Session
{
    internal IConfigurationEditor? SolutionEditor { get; set; }
    internal bool OwnsProcess => ManagedRun is not null;
    internal bool ExternalRunning => !OwnsProcess && RuntimeStatus.State == ZapretRuntimeState.Running;

    private static string[] Enabled(InstalledProfile[] items) =>
        items.Where(p => p.IsEnabled && !p.Profile.IsDemo).Select(p => p.Profile.Id).ToArray();

    // Called with stateGate held. Never take control of a process launched by another application.
    internal async Task<string> ApplySelectionAsync(IConfigurationEditor editor, UserState expected,
        InstalledProfile[] choices, ConfigurationPlan plan, bool undo, string? changedId = null)
    {
        if (State.Profiles != expected.Profiles || State.Settings.StrategyFile != expected.Settings.StrategyFile ||
            State.Settings.ZapretDirectory != expected.Settings.ZapretDirectory ||
            Installation is not { IsValid: true } install || !canSave)
            throw new InvalidOperationException("Набор решений изменился. Повторите проверку.");
        if (Filters.IsDirty) throw new InvalidOperationException("Сначала сохраните фильтры на «Обзоре».");
        var strategy = State.Settings.StrategyFile;
        var run = ManagedRun;
        if (run is not null && (!ReferenceEquals(run, runtimeController.Current) ||
            !string.Equals(run.StrategyFile, strategy, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("На «Обзоре» выберите запущенную стратегию.");
        if (IsRuntimeBusy) throw new InvalidOperationException("Дождитесь завершения операции с zapret.");
        var before = State;
        var last = before.LastInstall;
        if (!string.Equals(last?.Directory,install.Directory,StringComparison.OrdinalIgnoreCase)) last = null;
        var oldIds = last?.Active ?? (changedId is null ? [] : Enabled(before.Profiles));
        var oldVersion = before.Profiles.FirstOrDefault(p => p.Profile.Id == changedId)?.Profile;
        var matched = undo && last?.UndoStamp is not null && last.UndoStamp == plan.UndoRevision;
        if (matched)
        {
            var restore = last!.Previous.ToHashSet(StringComparer.OrdinalIgnoreCase);
            choices = before.Profiles.Select(p => p.Profile.IsDemo ? p : p with
            {
                IsEnabled = restore.Contains(p.Profile.Id),
                Profile = p.Profile.Id == last.ChangedId && last.PreviousEdition is { } prior ? prior : p.Profile
            }).ToArray();
        }
        var diskEdit = undo || plan.CanApply;
        if (!diskEdit && (changedId is null || plan.Revision is null))
            throw new InvalidOperationException("Списки недоступны для установки.");
        RuntimeOperation = undo ? "Восстанавливаем списки…" : "Применяем решения…";
        Publish();
        ConfigurationPlan? committed = null;
        var wrote = false;
        try
        {
            if (undo)
                await editor.UndoAsync(install, plan);
            else if (plan.CanApply)
                await editor.ApplyAsync(install, strategy, choices, plan);
            else
            {
                var current = await editor.CreateAsync(install, strategy, choices);
                if (current.Revision != plan.Revision) throw new InvalidOperationException("Списки изменились. Проверьте ещё раз.");
            }
            wrote = diskEdit;
            if (plan.CanApply && !undo)
            {
                committed = await editor.CreateAsync(install, strategy, choices);
                if (!committed.CanUndo) throw new InvalidOperationException("Не удалось проверить резервную копию.");
            }
            var history = undo && !matched || strategy is null ? null :
                new InstalledSelection(install.Directory, strategy, Enabled(choices), oldIds,
                    committed?.UndoRevision, changedId, undo ? null : oldVersion);
            await CommitAsync(before with { Profiles = choices, LastInstall = history }, publish: false);
            if (diskEdit && run is not null)
            {
                var result = await runtimeController.RestartAsync(install,run);
                if (!result.Succeeded)
                {
                    if (undo) return "Списки восстановлены. " + result.Message;
                    throw new InvalidOperationException(result.Message);
                }
                Filters.RuntimeRestarted();
            }
            var status = undo ? (matched ? "Списки и выбор решений восстановлены." : "Предыдущие списки восстановлены.")
                : diskEdit ? "Изменения применены." : "Нужные записи уже есть. Решение сохранено.";
            if (!diskEdit) return status;
            return status + (run is not null ? " zapret перезапущен."
                : ExternalRunning ? " Перезапустите внешний zapret." : " Настройки вступят в силу при запуске zapret.");
        }
        catch (Exception error) when (wrote && !undo)
        {
            log.Write(error);
            if (committed is not { CanUndo: true })
                throw new InvalidOperationException("Проверьте списки в «Моих решениях». Автооткат недоступен.",error);
            await editor.UndoAsync(install, committed);
            if (State != before) await CommitAsync(before, publish: false);
            var reason = error is InvalidOperationException ? error.Message : "Не удалось применить изменения.";
            if (run is not null && runtimeController.Current is null)
            {
                var recovery = await runtimeController.StartAsync(install,run.StrategyFile);
                reason += recovery.Succeeded ? " Прежняя стратегия запущена." : " " + recovery.Message;
            }
            throw new InvalidOperationException(reason + " Изменения списков отменены.",error);
        }
        finally
        {
            RuntimeOperation = null;
            await CheckIntegrationAsync(install, allowPrompt:false);
        }
    }
}
