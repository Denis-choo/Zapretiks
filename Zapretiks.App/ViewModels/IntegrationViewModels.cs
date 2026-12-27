using System.Windows.Input;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal abstract class IntegrationViewModel : ViewModel
{
    private ZapretInstallation? observedInstallation;
    private bool savingStrategy;
    private bool refreshingStrategy;

    protected IntegrationViewModel(Session session)
    {
        Session = session;
        session.Changed += RefreshIntegration;
    }

    protected Session Session { get; }
    public ICommand ChooseFolderCommand => Session.ChooseFolderCommand;
    public ICommand UseBundledFlowsealCommand => Session.UseBundledFlowsealCommand;
    public bool CanOfferBundledFlowseal => Session.CanOfferBundledFlowseal;
    public bool UsesBundledFlowseal => Session.UsesBundledFlowseal;
    public bool HasConnectedInstallation => Session.Installation is { IsValid: true };
    public bool CanSelectStrategy => HasConnectedInstallation && Session.CanSave && !savingStrategy && !Session.IsRuntimeBusy;
    public IReadOnlyList<string> Strategies { get; private set; } = [];

    public string? SelectedStrategy
    {
        get => Strategies.FirstOrDefault(strategy =>
            string.Equals(strategy, Session.State.Settings.StrategyFile, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (!refreshingStrategy && CanSelectStrategy && value is not null
                && value != SelectedStrategy && Strategies.Contains(value))
            {
                _ = SaveStrategyAsync(value);
            }
        }
    }

    public string IntegrationTitle => Session.Installation switch
    {
        { IsValid: true, Version: { } version } when UsesBundledFlowseal => $"Встроенная сборка {version}",
        { IsValid: true } when UsesBundledFlowseal => "Встроенная сборка",
        { IsValid: true } => "Папка подключена",
        { IsValid: false } => "Нужна проверка папки",
        _ => "Папка не подключена"
    };

    public string IntegrationDetail => Session.Installation switch
    {
        { IsValid: true } when Session.RejectedFolderDiagnostics.Count > 0 => "Для запуска выбрана прежняя папка.",
        { IsValid: true, Version: { } version } when !UsesBundledFlowseal => $"Версия {version}, стратегий: {Session.Installation.Strategies.Count}",
        { IsValid: true } => $"Доступно стратегий: {Session.Installation.Strategies.Count}",
        { IsValid: false } => "Проверьте, что архив полностью распакован, или выберите другую папку.",
        _ => "Выберите папку распакованной сборки zapret."
    };

    private void RefreshIntegration()
    {
        Raise(nameof(IntegrationTitle));
        Raise(nameof(IntegrationDetail));
        Raise(nameof(HasConnectedInstallation));
        Raise(nameof(CanSelectStrategy));
        Raise(nameof(CanOfferBundledFlowseal));
        Raise(nameof(UsesBundledFlowseal));

        refreshingStrategy = true;
        try
        {
            if (!ReferenceEquals(Session.Installation, observedInstallation))
            {
                observedInstallation = Session.Installation;
                Strategies = observedInstallation is { IsValid: true }
                    ? observedInstallation.Strategies.Select(item => item.FileName).ToArray() : [];
                Raise(nameof(Strategies));
            }
            Raise(nameof(SelectedStrategy));
        }
        finally
        {
            refreshingStrategy = false;
        }
    }

    private async Task SaveStrategyAsync(string strategy)
    {
        var directory = Session.Installation?.Directory;
        savingStrategy = true;
        Raise(nameof(CanSelectStrategy));
        try
        {
            await Session.UpdateSettingsAsync(settings =>
                HasConnectedInstallation && Session.Installation?.Directory == directory && Strategies.Contains(strategy)
                    ? settings with { StrategyFile = strategy } : settings);
        }
        catch (Exception error)
        {
            Session.Report(error);
        }
        finally
        {
            savingStrategy = false;
            RefreshIntegration();
        }
    }
}

internal sealed class HomeViewModel : IntegrationViewModel
{
    public HomeViewModel(Session session, CatalogViewModel catalog, ICommand openCatalog, ICommand openSettings)
        : base(session)
    {
        Catalog = catalog;
        OpenCatalogCommand = openCatalog;
        OpenSettingsCommand = openSettings;
        session.Changed += () =>
        {
            Raise(nameof(StatusText));
            Raise(nameof(StatusDetail));
            Raise(nameof(IsBusy));
            Raise(nameof(IsRunning));
            Raise(nameof(HasManagedRun));
            Raise(nameof(HasExternalRun));
            Raise(nameof(ShowRuntimeControls));
            Raise(nameof(ShowAccessRequest));
            Raise(nameof(ShowExternalStopAsPrimary));
            Raise(nameof(ShowExternalStopAsSecondary));
            Raise(nameof(ShowSwitch));
            Raise(nameof(HasConfiguredFolder));
            Raise(nameof(SetupNote));
        };
    }

    public bool IsBusy => Session.IsRuntimeBusy;
    private bool IsCheckingStatus => Session.IsCheckingStatus;
    public bool HasManagedRun => Session.ManagedRun is not null;
    public bool HasExternalRun => Session.ExternalProcesses.Length > 0;
    public bool ShowRuntimeControls => HasConfiguredFolder || HasExternalRun || ShowAccessRequest;
    public bool ShowAccessRequest => Session.CanRequestAccess && !HasManagedRun && !HasExternalRun;
    public bool ShowExternalStopAsPrimary => HasExternalRun && !HasManagedRun;
    public bool ShowExternalStopAsSecondary => HasExternalRun && HasManagedRun;
    public bool ShowSwitch => Session.ManagedRun is { } run && SelectedStrategy is { } selected &&
        !string.Equals(selected, run.StrategyFile, StringComparison.OrdinalIgnoreCase);
    public bool HasConfiguredFolder => Session.Installation is not null;
    public string SetupNote => Session.IsPreparingBundledFlowseal ? "Готовим встроенную сборку…" : "";
    public string SetupButtonText => Session.HasBundledFlowseal ? "Подключить встроенную сборку" : "Выбрать папку";
    public ICommand SetupCommand => Session.HasBundledFlowseal ? UseBundledFlowsealCommand : ChooseFolderCommand;
    public bool IsRunning => !IsCheckingStatus && (Session.RuntimeStatus.State == ZapretRuntimeState.Running || HasExternalRun);
    public string StatusText => Session.RuntimeOperation ?? (IsCheckingStatus ? "Проверяем состояние…" :
        ShowAccessRequest ? "Нужны права администратора" :
        ShowExternalStopAsPrimary ? "Запущен отдельно" : Session.RuntimeStatus.State switch
    {
        ZapretRuntimeState.Disconnected => "Подключите папку zapret",
        ZapretRuntimeState.Unavailable => "Проверьте папку zapret",
        ZapretRuntimeState.Running => HasManagedRun ? "Запущен" : "Запущен вне Zapretiks",
        ZapretRuntimeState.NotRunning => "Не запущен",
        _ => "Статус неизвестен"
    });
    public string StatusDetail
    {
        get
        {
            if (Session.RuntimeOperation is not null)
                return Session.RuntimeOperationStrategy is { } active &&
                    !string.Equals(active, SelectedStrategy, StringComparison.OrdinalIgnoreCase) ? active : "";
            if (IsCheckingStatus)
                return "";
            if (ShowAccessRequest)
                return Session.AccessRequestMessage ?? "Нужен доступ к запущенному процессу zapret.";

            var status = Session.RuntimeStatus;
            var detail = status.State switch
            {
                ZapretRuntimeState.Disconnected => "",
                ZapretRuntimeState.Unavailable => "Нет доступа к папке или не хватает файлов.",
                ZapretRuntimeState.Running when Session.ManagedRun is { } run => ShowSwitch ? $"Сейчас работает {run.StrategyFile}" : "",
                _ when ShowExternalStopAsPrimary => "",
                ZapretRuntimeState.Running => "Не удалось определить процесс для остановки.",
                ZapretRuntimeState.NotRunning when status.OtherProcessCount > 0 => "Запущен zapret из другой папки.",
                ZapretRuntimeState.NotRunning => "",
                _ when status.AccessDenied => "Windows не разрешила проверить zapret.",
                _ => "Не удалось проверить zapret. Повторите попытку."
            };

            if (ShowExternalStopAsSecondary)
                detail += $" Отдельных запусков: {Session.ExternalProcesses.Length}.";
            if (status.State == ZapretRuntimeState.Running && status.UnresolvedProcessCount > 0)
                detail += $" Без доступа: {status.UnresolvedProcessCount}.";

            return detail.TrimStart();
        }
    }
    public ICommand RefreshStatusCommand => Session.RefreshStatusCommand;
    public ICommand StartCommand => Session.StartCommand;
    public ICommand StopCommand => Session.StopCommand;
    public ICommand StopExternalCommand => Session.StopExternalCommand;
    public ICommand SwitchCommand => Session.SwitchCommand;
    public ICommand RestartCommand => Session.RestartCommand;
    public FilterViewModel Filters => Session.Filters;
    public CatalogViewModel Catalog { get; }
    public ICommand OpenCatalogCommand { get; }
    public ICommand OpenSettingsCommand { get; }
}

internal sealed class SettingsViewModel : IntegrationViewModel
{
    public SettingsViewModel(Session session, ICommand showOnboarding, StartupViewModel startup) : base(session)
    {
        Startup = startup;
        ShowOnboardingCommand = showOnboarding;
        session.Changed += Refresh;
    }

    public StartupViewModel Startup { get; }
    public string FolderDisplay => Session.State.Settings.ZapretDirectory ?? "Папка ещё не выбрана";
    public string FolderLabel => UsesBundledFlowseal ? IntegrationTitle : FolderDisplay;
    public bool HasDiagnosticWarning => !HasConnectedInstallation || Diagnostics.Count > 0;
    public string DiagnosticLabel => Session.RejectedFolderDiagnostics.Count > 0 ? "Не удалось подключить выбранную папку"
        : HasDiagnosticWarning ? "Проверьте файлы сборки" : "Основные файлы найдены";
    public bool HasDiagnosis => Session.Installation is not null || Session.RejectedFolderDiagnostics.Count > 0;
    public IReadOnlyList<string> Diagnostics => Session.RejectedFolderDiagnostics.Count > 0
        ? Session.RejectedFolderDiagnostics
        : Session.Installation?.Diagnostics ?? [];
    public string DataFolderDisplay => Session.DataDirectory;
    public string VersionText => typeof(App).Assembly.GetName().Version!.ToString(3);
    public ICommand RefreshIntegrationCommand => Session.RefreshIntegrationCommand;
    public ICommand OpenDataFolderCommand => Session.OpenDataFolderCommand;
    public ICommand OpenUpstreamCommand => Session.OpenUpstreamCommand;
    public ICommand ShowOnboardingCommand { get; }

    private void Refresh()
    {
        Raise(nameof(FolderDisplay));
        Raise(nameof(FolderLabel));
        Raise(nameof(HasDiagnosticWarning));
        Raise(nameof(DiagnosticLabel));
        Raise(nameof(Diagnostics));
        Raise(nameof(HasDiagnosis));
    }
}
