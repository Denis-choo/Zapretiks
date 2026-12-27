using System.ComponentModel;
using System.IO;
using System.Security;
using System.Windows.Input;

namespace Zapretiks.App.ViewModels;

internal sealed class StartupViewModel : ViewModel
{
    private readonly Session session;
    private readonly IStartupRegistration? registration;
    private StartupState state;
    private string? error;
    private bool registering;
    private bool canRevoke;

    public StartupViewModel(Session session, IStartupRegistration? registration, bool trayAvailable)
    {
        this.session = session;
        this.registration = registration;
        TrayAvailable = trayAvailable;
        SwitchLoginCommand = session.Command(() => RegisterAsync(!StartOnLogin), () => CanChangeLogin);
        SwitchCopyCommand = session.Command(() => RegisterAsync(true), () => !registering && session.HasStartupStrategy);
        RevokeCommand = session.Command(() => RegisterAsync(false, revoke: true), () => !registering && CanRevoke);
        SwitchCloseCommand = session.Command(ChangeCloseAsync, () => CanChangeClose);
        session.Changed += RefreshBindings;
        Reload();
    }

    public ICommand SwitchLoginCommand { get; }
    public ICommand SwitchCopyCommand { get; }
    public ICommand RevokeCommand { get; }
    public ICommand SwitchCloseCommand { get; }
    public bool TrayAvailable { get; }
    public bool CanChangeClose => TrayAvailable && session.CanSave;
    public bool CloseToTray => TrayAvailable && session.State.Settings.CloseToTray;
    public bool StartOnLogin => state is StartupState.Enabled or StartupState.OtherCopy or StartupState.Legacy or StartupState.Repair;
    public bool CanRevoke => canRevoke && !StartOnLogin;
    public bool NeedsSetup => OtherCopy || state == StartupState.Repair || state == StartupState.Legacy && session.UsesBundledFlowseal;
    public string SetupAction => OtherCopy ? "Запускать эту копию" : state == StartupState.Repair
        ? "Восстановить автозапуск" : "Настроить без запросов";
    public bool OtherCopy => state == StartupState.OtherCopy;
    public bool CanChangeLogin => !registering && (StartOnLogin || state == StartupState.Disabled && session.HasStartupStrategy);
    public string? Error { get => error; private set => Set(ref error, value); }

    public string LoginDetail => state switch
    {
        _ when registering => "Настраиваем автозапуск…",
        StartupState.OtherCopy => "В автозапуске указана другая копия Zapretiks.",
        StartupState.Unavailable when registration is null => "Автозапуск доступен в обычном режиме Zapretiks.",
        StartupState.Unavailable => "Не удалось прочитать запись автозапуска Windows.",
        _ when !session.HasStartupStrategy => "Выберите стратегию на «Обзоре».",
        StartupState.Repair => "Компонент фонового запуска недоступен. Восстановите его для следующего входа.",
        StartupState.Enabled when !session.UsesBundledFlowseal => "Включите встроенную сборку. Сторонний BAT автоматически не запустится.",
        _ when !session.UsesBundledFlowseal => "Для внешней сборки Windows запросит подтверждение при каждом входе.",
        StartupState.Legacy => "Сейчас Windows запрашивает права при каждом входе.",
        StartupState.Enabled => $"В фоне со стратегией {session.State.Settings.StrategyFile}.",
        _ when CanRevoke => "Автозапуск выключен. Разрешение для встроенной сборки сохранено.",
        _ => "Подтвердите права администратора один раз при включении."
    };

    public string CloseAction => CloseToTray ? "Свернуть в трей" : "Закрыть";
    public string CloseDetail => !TrayAvailable ? "Значок в трее недоступен." :
        CloseToTray ? "Окно скроется, zapret продолжит работать." :
        "Вместе с окном закроется и запущенный здесь zapret.";

    public void Reload()
    {
        Error = null;
        ReadRegistration();
    }

    private void ReadRegistration()
    {
        try
        {
            state = registration?.Read() ?? StartupState.Unavailable;
            canRevoke = state == StartupState.Disabled && registration?.CanRevoke == true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            state = StartupState.Unavailable;
        }
        RefreshBindings();
    }

    private async Task RegisterAsync(bool enable, bool revoke = false)
    {
        if (registration is null || registering || enable && !session.HasStartupStrategy) return;
        Error = null;
        registering = true;
        RefreshBindings();
        var bundled = session.UsesBundledFlowseal;
        try
        {
            if (revoke) await registration.RevokeAsync();
            else await registration.SetEnabledAsync(enable, bundled);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Error = "Запрос отменён. Настройка не изменена.";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException or
            InvalidOperationException or Win32Exception)
        {
            Error = ex is InvalidOperationException ? ex.Message : "Windows не разрешила изменить автозапуск.";
        }
        finally
        {
            registering = false;
            ReadRegistration();
        }
        var expected = !enable ? StartupState.Disabled : bundled ? StartupState.Enabled : StartupState.Legacy;
        if (Error is null && (state != expected || revoke && CanRevoke))
            Error = "Windows не сохранила настройку автозапуска.";
    }

    private async Task ChangeCloseAsync()
    {
        Error = null;
        try { await session.UpdateSettingsAsync(s => s with { CloseToTray = !s.CloseToTray }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Error = "Не удалось сохранить настройку закрытия окна.";
        }
        finally { RefreshBindings(); }
    }

    private void RefreshBindings()
    {
        Raise(nameof(StartOnLogin));
        Raise(nameof(OtherCopy));
        Raise(nameof(NeedsSetup));
        Raise(nameof(SetupAction));
        Raise(nameof(CanRevoke));
        Raise(nameof(CanChangeLogin));
        Raise(nameof(LoginDetail));
        Raise(nameof(CanChangeClose));
        Raise(nameof(CloseToTray));
        Raise(nameof(CloseAction));
        Raise(nameof(CloseDetail));
    }
}
