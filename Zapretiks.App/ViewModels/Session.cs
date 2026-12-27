using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal enum NotificationKind { Information, Success, Warning, Error }

internal sealed partial class Session
{
    private readonly IUserStore store;
    private readonly IZapretInspector inspector;
    private readonly IZapretRuntimeInspector runtimeInspector;
    private readonly IZapretRuntimeController runtimeController;
    private readonly BundledFlowseal? bundledFlowseal;
    private readonly LocalLog log;
    private readonly SemaphoreSlim stateGate = new(1);
    private bool canSave;

    public Session(IUserStore store, IZapretInspector inspector, DesktopDialogs dialogs, LocalLog log)
        : this(store, inspector, dialogs, log, new FlowsealRuntimeInspector()) { }

    public Session(IUserStore store, IZapretInspector inspector, DesktopDialogs dialogs, LocalLog log,
        IZapretRuntimeInspector runtimeInspector)
        : this(store, inspector, dialogs, log, runtimeInspector, new FlowsealRuntimeController()) { }

    public Session(IUserStore store, IZapretInspector inspector, DesktopDialogs dialogs, LocalLog log,
        IZapretRuntimeInspector runtimeInspector, IZapretRuntimeController runtimeController)
        : this(store, inspector, dialogs, log, runtimeInspector, runtimeController, null) { }

    public Session(IUserStore store, IZapretInspector inspector, DesktopDialogs dialogs, LocalLog log,
        IZapretRuntimeInspector runtimeInspector, IZapretRuntimeController runtimeController, BundledFlowseal? bundledFlowseal)
    {
        this.store = store;
        this.inspector = inspector;
        this.runtimeInspector = runtimeInspector;
        this.runtimeController = runtimeController;
        this.bundledFlowseal = bundledFlowseal;
        this.log = log;
        Dialogs = dialogs;
        Filters = new(this);
        ChooseFolderCommand = Command(ChooseFolderAsync, () => CanChooseFolder);
        UseBundledFlowsealCommand = Command(() => UseBundledFlowsealAsync(), () => CanChooseFolder && CanOfferBundledFlowseal);
        RefreshStatusCommand = Command(() => RefreshIntegrationAsync(),
            () => (State.Settings.ZapretDirectory is not null || CanRequestAccess) && !IsRuntimeBusy);
        RefreshIntegrationCommand = RefreshStatusCommand;
        StartCommand = Command(() => ControlRuntimeAsync(RuntimeAction.Start), () => CanStart);
        SwitchCommand = Command(() => ControlRuntimeAsync(RuntimeAction.Switch), () => CanSwitch);
        RestartCommand = Command(() => ControlRuntimeAsync(RuntimeAction.Restart), () => CanRestart);
        StopCommand = Command(() => ControlRuntimeAsync(RuntimeAction.Stop), () => CanStop);
        StopExternalCommand = Command(StopExternalAsync, () => !IsRuntimeBusy && ExternalProcesses.Length > 0);
        OpenDataFolderCommand = Action(() =>
        {
            Directory.CreateDirectory(DataDirectory);
            OpenWithShell(DataDirectory);
        });
        OpenUpstreamCommand = Action(() => OpenWithShell("https://github.com/Flowseal/zapret-discord-youtube"));
    }

    public DesktopDialogs Dialogs { get; }
    public FilterViewModel Filters { get; }
    public bool CanSave => canSave;
    public UserState State { get; private set; } = UserState.Empty;
    public ZapretInstallation? Installation { get; private set; }
    public ZapretRuntimeStatus RuntimeStatus { get; private set; } = new(ZapretRuntimeState.Disconnected);
    public bool CanRequestAccess => RuntimeStatus.AccessDenied && runtimeController is ElevatedRuntime;
    public string? AccessRequestMessage { get; private set; }
    public bool IsCheckingStatus { get; private set; }
    public ManagedZapretRun? ManagedRun { get; private set; }
    public ZapretProcessIdentity[] ExternalProcesses => RuntimeStatus.IdentifiedProcesses
        .Where(process => process.ProcessId != ManagedRun?.ProcessId).ToArray();
    public string? RuntimeOperation { get; private set; }
    public string? RuntimeOperationStrategy { get; private set; }
    public bool IsRuntimeBusy => IsPreparingBundledFlowseal || IsCheckingStatus || RuntimeOperation is not null;
    public bool HasBundledFlowseal => bundledFlowseal is not null;
    public bool IsPreparingBundledFlowseal { get; private set; }
    public bool UsesBundledFlowseal => bundledFlowseal is not null &&
        StringComparer.OrdinalIgnoreCase.Equals(Installation?.Directory, bundledFlowseal.InstallDirectory);
    public bool CanOfferBundledFlowseal => bundledFlowseal is not null &&
        (!UsesBundledFlowseal || Installation?.IsValid != true);
    public bool CanChooseFolder => canSave && !IsRuntimeBusy && ManagedRun is null;
    private bool HasStrategy(string? file) => Installation is { IsValid: true } install &&
        install.Strategies.Any(strategy => StringComparer.OrdinalIgnoreCase.Equals(strategy.FileName, file));
    public bool HasStartupStrategy => canSave && HasStrategy(State.Settings.StrategyFile);
    private bool CanStart => !Filters.IsDirty && !IsRuntimeBusy && ManagedRun is null && HasStrategy(State.Settings.StrategyFile) &&
        RuntimeStatus is { State: ZapretRuntimeState.NotRunning, OtherProcessCount: 0, UnresolvedProcessCount: 0 };
    private bool CanChangeRun => !Filters.IsDirty && !IsRuntimeBusy &&
        RuntimeStatus is { State: ZapretRuntimeState.Running, MatchingProcessCount: 1, OtherProcessCount: 0, UnresolvedProcessCount: 0 };
    private bool CanSwitch => CanChangeRun && ManagedRun is { } run && HasStrategy(State.Settings.StrategyFile) &&
        !StringComparer.OrdinalIgnoreCase.Equals(run.StrategyFile, State.Settings.StrategyFile);
    private bool CanRestart => CanChangeRun && ManagedRun is { } run && HasStrategy(run.StrategyFile);
    private bool CanStop => !IsRuntimeBusy && ManagedRun is not null;
    public IReadOnlyList<string> RejectedFolderDiagnostics { get; private set; } = [];
    public string DataDirectory => store.DataDirectory;
    public ICommand ChooseFolderCommand { get; }
    public ICommand UseBundledFlowsealCommand { get; }
    public ICommand RefreshIntegrationCommand { get; }
    public ICommand RefreshStatusCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand StopExternalCommand { get; }
    public ICommand SwitchCommand { get; }
    public ICommand RestartCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand OpenUpstreamCommand { get; }
    public event Action? Changed;
    public event Action<string, NotificationKind>? Notification;

    public async Task MonitorRuntimeAsync()
    {
        if (!canSave || IsRuntimeBusy || !await stateGate.WaitAsync(0))
            return;
        try
        {
            var observed = await InspectRuntimeAsync(allowPrompt: false);
            var run = runtimeController.Current;
            if (ReferenceEquals(run, ManagedRun) &&
                (observed with { CheckedAt = RuntimeStatus.CheckedAt, IdentifiedProcesses = RuntimeStatus.IdentifiedProcesses }) == RuntimeStatus &&
                observed.IdentifiedProcesses.SequenceEqual(RuntimeStatus.IdentifiedProcesses))
                return;
            var ended = ManagedRun is not null && run is null;
            RuntimeStatus = observed;
            ManagedRun = run;
            Publish();
            if (ended) Notify("zapret завершил работу.", NotificationKind.Warning);
        }
        catch (Exception error) { log.Write(error); }
        finally { stateGate.Release(); }
    }

    public async Task InitializeAsync(bool startAtLogin = false)
    {
        try
        {
            State = await store.LoadAsync();
            canSave = true;
        }
        catch (Exception error)
        {
            log.Write(error);
            Notify("Не удалось загрузить локальные данные. Подробности есть в журнале.", NotificationKind.Error);
        }

        if (bundledFlowseal is not null && canSave && !State.Settings.UseExternalFlowseal)
        {
            await UseBundledFlowsealAsync(startAtLogin);
        }
        else if (State.Settings.ZapretDirectory is not null)
        {
            try
            {
                await RefreshIntegrationAsync(allowPrompt: !startAtLogin);
            }
            catch (Exception error)
            {
                Report(error);
            }
        }
        Publish();
        if (startAtLogin && canSave)
            await StartOnLoginAsync();
    }

    private async Task StartOnLoginAsync()
    {
        if (!HasStartupStrategy)
        {
            Notify("Автозапуск пропущен. Проверьте папку zapret и стратегию на «Обзоре».", NotificationKind.Warning);
            return;
        }
        if (ManagedRun is not null) return;
        if (RuntimeStatus.State == ZapretRuntimeState.Running || RuntimeStatus.OtherProcessCount > 0)
        {
            Notify("Другой zapret уже работает. Вторая копия не запущена.", NotificationKind.Information);
            return;
        }
        if (!CanStart || RuntimeStatus.AccessDenied)
        {
            Notify("Автозапуск пропущен. Проверьте состояние zapret на «Обзоре».", NotificationKind.Warning);
            return;
        }
        try { await ControlRuntimeAsync(RuntimeAction.Start); }
        catch (Exception error) { Report(error); }
    }

    public ICommand Command(Func<Task> run, Func<bool>? canRun = null) =>
        new UiCommand(_ => run(), Report, canRun is null ? null : _ => canRun());

    public ICommand Command(Func<object?, Task> run, Predicate<object?>? canRun = null) =>
        new UiCommand(run, Report, canRun);

    public ICommand Action(Action run) => Command(() =>
    {
        run();
        return Task.CompletedTask;
    });

    public Task UpdateSettingsAsync(Func<UserSettings, UserSettings> update) =>
        UpdateAsync(state => state with { Settings = update(state.Settings) });

    public async Task UpdateAsync(Func<UserState, UserState> update)
    {
        await stateGate.WaitAsync();
        try
        {
            var previousDirectory = State.Settings.ZapretDirectory;
            await CommitAsync(update(State), publish: false);
            if (!StringComparer.OrdinalIgnoreCase.Equals(previousDirectory, State.Settings.ZapretDirectory))
                await CheckIntegrationAsync();
            else
                Publish();
        }
        finally
        {
            stateGate.Release();
        }
    }

    public void Notify(string message, NotificationKind kind = NotificationKind.Information) => Notification?.Invoke(message, kind);

    public void Report(Exception error)
    {
        log.Write(error);
        Notify(error switch
        {
            InvalidDataException or InvalidOperationException or ArgumentException => error.Message,
            UnauthorizedAccessException => "Windows не разрешила доступ к выбранному файлу или папке.",
            IOException => "Не удалось прочитать или сохранить файл. Проверьте, что он доступен.",
            _ => "Операция не завершилась. Подробности есть в журнале приложения."
        }, NotificationKind.Error);
    }

    public async Task<bool> ChooseFolderAsync()
    {
        if (!CanChooseFolder)
            return false;
        var folder = Dialogs.ChooseFolder();
        if (folder is null)
            return false;

        await stateGate.WaitAsync();
        try
        {
            if (runtimeController.Current is not null)
            {
                Notify("Сначала остановите zapret в разделе «Обзор».", NotificationKind.Warning);
                return false;
            }
            var result = await inspector.InspectAsync(folder);
            if (!result.IsValid)
            {
                RejectedFolderDiagnostics = result.Diagnostics;
                Notify($"Не удалось подключить папку. {result.Diagnostics.FirstOrDefault()}", NotificationKind.Warning);
                Publish();
                return false;
            }

            var useExternal = !StringComparer.OrdinalIgnoreCase.Equals(result.Directory, bundledFlowseal?.InstallDirectory);
            await ConnectAsync(result, useExternal);
            Notify("Папка сборки подключена.", NotificationKind.Success);
            return true;
        }
        finally
        {
            stateGate.Release();
        }
    }

    private async Task UseBundledFlowsealAsync(bool startAtLogin = false)
    {
        if (bundledFlowseal is null)
            return;
        await RunExclusiveAsync(async () =>
        {
            if (!CanChooseFolder || runtimeController.Current is not null)
                return;
            IsPreparingBundledFlowseal = true;
            Publish();
            try
            {
                var result = await bundledFlowseal.PrepareAsync();
                if (!result.IsValid)
                    throw new InvalidDataException(result.Diagnostics.FirstOrDefault() ?? "Проверьте папку данных.");
                await ConnectAsync(result, useExternal: false, startAtLogin);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log.Write(error);
                Notify("Не удалось подготовить встроенную сборку. Проверьте раздел «Настройки».", NotificationKind.Warning);
                RejectedFolderDiagnostics = [error is InvalidDataException
                    ? error.Message
                    : "Проверьте доступ к папке данных и попробуйте подключить встроенную сборку снова."];
            }
            finally
            {
                IsPreparingBundledFlowseal = false;
                Publish();
            }
        });
    }

    private async Task ConnectAsync(ZapretInstallation installation, bool useExternal, bool startAtLogin = false)
    {
        var strategy = installation.Strategies.FirstOrDefault(item =>
            StringComparer.OrdinalIgnoreCase.Equals(item.FileName, State.Settings.StrategyFile))
            ?? installation.Strategies.FirstOrDefault();
        var settings = State.Settings with
        {
            ZapretDirectory = installation.Directory,
            // At login never substitute the first available BAT for a missing selection.
            StrategyFile = startAtLogin ? State.Settings.StrategyFile : strategy?.FileName,
            OnboardingCompleted = true,
            UseExternalFlowseal = useExternal
        };
        await CommitAsync(State with { Settings = settings }, publish: false);
        RejectedFolderDiagnostics = [];
        await CheckIntegrationAsync(installation, allowPrompt: !startAtLogin);
    }

    public async Task RunExclusiveAsync(Func<Task> operation)
    {
        await stateGate.WaitAsync();
        try { await operation(); }
        finally { stateGate.Release(); }
    }

    private enum RuntimeAction { Start, Switch, Restart, Stop }

    private async Task ControlRuntimeAsync(RuntimeAction action)
    {
        // Capture the user's choice before queued changes to the folder or strategy are saved.
        var directory = Installation?.Directory;
        var strategy = State.Settings.StrategyFile;
        var run = ManagedRun;
        await RunExclusiveAsync(async () =>
        {
            var unchangedSelection = StringComparer.OrdinalIgnoreCase.Equals(directory, Installation?.Directory) &&
                StringComparer.OrdinalIgnoreCase.Equals(strategy, State.Settings.StrategyFile);
            var sameRun = ReferenceEquals(run, ManagedRun);
            var canRun = action switch
            {
                RuntimeAction.Start => CanStart && unchangedSelection,
                RuntimeAction.Switch => CanSwitch && unchangedSelection && sameRun,
                RuntimeAction.Restart => CanRestart && sameRun,
                _ => CanStop && sameRun
            };
            if (!canRun)
            {
                Notify("Стратегия или состояние zapret изменились. Проверьте статус и повторите действие.", NotificationKind.Warning);
                return;
            }
            RuntimeOperationStrategy = action is RuntimeAction.Start or RuntimeAction.Switch ? strategy : run?.StrategyFile;
            RuntimeOperation = action switch
            {
                RuntimeAction.Start => "Запускаем zapret…",
                RuntimeAction.Switch => "Меняем стратегию…",
                RuntimeAction.Restart => "Перезапускаем zapret…",
                _ => "Останавливаем zapret…"
            };
            Publish();
            try
            {
                var result = action switch
                {
                    RuntimeAction.Start => await runtimeController.StartAsync(Installation!, strategy!),
                    RuntimeAction.Switch => await runtimeController.SwitchAsync(Installation!, strategy!),
                    RuntimeAction.Restart => await runtimeController.RestartAsync(Installation!, run!),
                    _ => await runtimeController.StopAsync()
                };
                if (result.Succeeded) Filters.RuntimeRestarted();
                ReportRuntimeResult(result);
            if (result.Succeeded && action is RuntimeAction.Switch or RuntimeAction.Start &&
                SolutionEditor is { } editor && State.LastInstall is { Active.Length: > 0 } previous &&
                previous.Strategy != strategy && Installation is { } target &&
                StringComparer.OrdinalIgnoreCase.Equals(previous.Directory, target.Directory))
            {
                var check = await editor.CreateAsync(target, strategy, State.Profiles);
                if (check.BlockedSolutions.Length != 0 || check.CanApply)
                    Notify("Стратегия изменилась. Проверьте совместимость в «Моих решениях».", NotificationKind.Warning);
            }
            }
            finally
            {
                RuntimeOperation = null;
                RuntimeOperationStrategy = null;
                await CheckIntegrationAsync();
            }
        });
    }

    private async Task StopExternalAsync()
    {
        var targets = ExternalProcesses;
        if (targets.Length == 0 || !Dialogs.ConfirmExternalStop(targets))
            return;

        await RunExclusiveAsync(async () =>
        {
            if (IsRuntimeBusy)
                return;
            RuntimeOperation = "Останавливаем внешний zapret…";
            Publish();
            try { ReportRuntimeResult(await runtimeController.StopExternalAsync(targets)); }
            finally
            {
                RuntimeOperation = null;
                await CheckIntegrationAsync();
            }
        });
    }

    private void ReportRuntimeResult(RuntimeControlResult result) => Notify(result.Message, result.Cancelled
        ? NotificationKind.Information : result.Succeeded ? NotificationKind.Success : NotificationKind.Warning);

    private async Task RefreshIntegrationAsync(bool allowPrompt = true)
    {
        await stateGate.WaitAsync();
        try
        {
            RejectedFolderDiagnostics = [];
            await CheckIntegrationAsync(allowPrompt: allowPrompt);
        }
        finally
        {
            stateGate.Release();
        }
    }

    private async Task<ZapretRuntimeStatus> InspectRuntimeAsync(bool allowPrompt)
    {
        var observed = await runtimeInspector.InspectAsync(Installation);
        if (runtimeController is not ElevatedRuntime elevated)
            return observed;
        if (!observed.AccessDenied && !elevated.ScheduledActive)
        {
            elevated.CloseInspection();
            AccessRequestMessage = null;
            return observed;
        }

        try
        {
            var inspected = await elevated.InspectAsync(Installation, allowPrompt);
            if (inspected is null)
                return observed;
            AccessRequestMessage = inspected.AccessDenied ? "Windows не разрешила проверить zapret." : null;
            return inspected;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            AccessRequestMessage = "Запрос прав отменён.";
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.Write(error);
            AccessRequestMessage = "Не удалось проверить zapret с правами администратора.";
        }
        return observed;
    }

    private async Task CheckIntegrationAsync(ZapretInstallation? inspectedInstallation = null, bool allowPrompt = false)
    {
        IsCheckingStatus = true;
        RuntimeStatus = new(ZapretRuntimeState.Unknown);
        Publish();
        try
        {
            Installation = inspectedInstallation ?? (State.Settings.ZapretDirectory is { } directory
                ? await inspector.InspectAsync(directory) : null);
            await Filters.ReloadAsync();
            RuntimeStatus = await InspectRuntimeAsync(allowPrompt);
        }
        catch
        {
            RuntimeStatus = new(ZapretRuntimeState.Unknown, CheckedAt: DateTimeOffset.Now);
            Notify("Не удалось проверить состояние zapret. Повторите проверку.", NotificationKind.Warning);
        }
        finally
        {
            ManagedRun = runtimeController.Current;
            IsCheckingStatus = false;
            Publish();
        }
    }

    private async Task CommitAsync(UserState next, bool publish = true)
    {
        if (!canSave)
            throw new InvalidOperationException("Локальные данные недоступны для сохранения. Проверьте папку данных в настройках.");
        if (next == State)
            return;

        await store.SaveAsync(next);
        if (!StringComparer.OrdinalIgnoreCase.Equals(State.Settings.ZapretDirectory, next.Settings.ZapretDirectory))
            Installation = null;
        State = next;
        if (publish)
            Publish();
    }

    private void Publish()
    {
        Changed?.Invoke();
        CommandManager.InvalidateRequerySuggested();
    }

    private static void OpenWithShell(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
