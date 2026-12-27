using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Principal;
using System.Windows.Threading;
using Zapretiks.App;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private static async Task CheckStartupAsync(string directory)
    {
        const string app = @"C:\Новая папка\Zapretiks.App.exe";
        Check(WindowsStartup.Command(app) == $"\"{app}\" --autostart" &&
              WindowsStartup.Identify(WindowsStartup.Command(app), app) == StartupState.Legacy &&
            WindowsStartup.Identify(WindowsStartup.QuietCommand(app), app) == StartupState.Enabled &&
            WindowsStartup.Identify(WindowsStartup.QuietCommand(app) + " --extra", app) == StartupState.Unavailable &&
            WindowsStartup.Identify(WindowsStartup.QuietCommand(@"D:\Old\Zapretiks.App.exe"), app) == StartupState.OtherCopy &&
              WindowsStartup.Identify(null, app) == StartupState.Disabled &&
              WindowsStartup.Identify(WindowsStartup.Command(@"D:\Old\Zapretiks.App.exe"), app) == StartupState.OtherCopy &&
              WindowsStartup.Identify(WindowsStartup.Command(@"D:\Other.exe"), app) == StartupState.Unavailable &&
              WindowsStartup.Identify(WindowsStartup.Command(app) + " --extra", app) == StartupState.Unavailable,
            "Неверно распознана запись автозапуска Windows.");

        using (var owner = new ClientInstance(directory, background: true))
        {
            var opened = 0;
            owner.Listen(Dispatcher.CurrentDispatcher, () => opened++);
            using var auto = new ClientInstance(directory, background: true);
            using var duplicate = new ClientInstance(directory, background: false);
            using var separate = new ClientInstance(directory + "-demo", background: false);
            Check(owner.IsFirst && !auto.IsFirst && !duplicate.IsFirst && separate.IsFirst, "Нарушена изоляция экземпляров.");
            await Until(() => opened == 1, "Ярлык не вернул окно из трея.");
        }
        Console.WriteLine("PASS Повторный запуск возвращает окно существующего клиента.");

        var store = new JsonUserStore(directory);
        var inspector = new FlowsealInspector();
        Session Create(LoginRuntime runtime) => new(store, inspector, new DesktopDialogs(), new LocalLog(directory),
            runtime, runtime, new BundledFlowseal(directory, inspector));

        using var manual = new LoginRuntime();
        var session = Create(manual);
        await session.InitializeAsync();
        await CheckQuietLoginAsync(session.Installation!);
        var registration = new TestRegistration();
        var settings = new StartupViewModel(session, registration, trayAvailable: true);
        Check(manual.Starts == 0 && !settings.StartOnLogin && settings.CanChangeLogin && settings.CloseToTray,
            "Обновление неожиданно изменило автозапуск или отключило трей.");
        Check(!new StartupViewModel(session, null, false).CloseToTray, "Без трея скрывать окно нельзя.");
        Execute(settings.SwitchLoginCommand);
        Check(settings.StartOnLogin && registration.State == StartupState.Enabled, "Не включился автозапуск.");
        registration.Deny = true;
        Execute(settings.SwitchLoginCommand);
        Check(settings.StartOnLogin && settings.Error is not null, "Не показана ошибка записи настройки Windows.");
        registration.Deny = false;
        registration.State = StartupState.Legacy;
        settings.Reload();
        Check(settings.NeedsSetup && settings.StartOnLogin, "Старый автозапуск не предложено обновить.");
        registration.Cancel = true;
        Execute(settings.SwitchCopyCommand);
        Check(registration.State == StartupState.Legacy && settings.Error?.Contains("отменён") == true,
            "При отмене UAC прежняя настройка должна сохраниться.");
        registration.Cancel = false;
        Execute(settings.SwitchCopyCommand);
        Check(!settings.NeedsSetup && settings.StartOnLogin && settings.Error is null,
            "Не удалось обновить старую настройку.");
        registration.State = StartupState.OtherCopy;
        settings.Reload();
        Check(settings.OtherCopy, "Не показана старая копия.");
        Execute(settings.SwitchCopyCommand);
        Check(!settings.OtherCopy && settings.StartOnLogin, "Не обновлён путь к приложению.");
        Execute(settings.SwitchLoginCommand);
        Check(!settings.StartOnLogin && registration.State == StartupState.Disabled, "Автозапуск не отключён.");
        Execute(settings.SwitchCloseCommand);
        await Until(() => !settings.CloseToTray, "Не сохранено поведение при закрытии.");
        Check(!(await store.LoadAsync()).Settings.CloseToTray, "Поведение при закрытии потеряно при сохранении.");
        Console.WriteLine("PASS Независимые настройки автозапуска и трея, перенос приложения и отказ в записи.");

        var selected = session.Installation!.Strategies.Last().FileName;
        await session.UpdateSettingsAsync(s => s with { StrategyFile = selected });
        using var runtime = new LoginRuntime();
        var login = Create(runtime);
        await login.InitializeAsync(startAtLogin: true);
        Check(runtime.Starts == 1 && login.ManagedRun?.StrategyFile == selected, "Не запустилась сохранённая стратегия.");
        Execute(login.StopCommand);
        await Until(() => !login.IsRuntimeBusy && login.ManagedRun is null, "Остановка после автозапуска.");
        await login.MonitorRuntimeAsync();
        Check(runtime.Starts == 1 && runtime.Current is null, "Ручная остановка привела к повторному запуску.");
        Console.WriteLine("PASS Запуск выбранной стратегии при входе и ручная остановка без перезапуска.");

        foreach (var status in new[] {
            new ZapretRuntimeStatus(ZapretRuntimeState.Running, MatchingProcessCount: 1),
            new ZapretRuntimeStatus(ZapretRuntimeState.NotRunning, OtherProcessCount: 1),
            new ZapretRuntimeStatus(ZapretRuntimeState.Unknown, UnresolvedProcessCount: 1),
            new ZapretRuntimeStatus(ZapretRuntimeState.NotRunning, AccessDeniedProcessCount: 1) })
        {
            using var blocked = new LoginRuntime { Status = status };
            await Create(blocked).InitializeAsync(startAtLogin: true);
            Check(blocked.Starts == 0, "Автозапуск при конфликте процессов.");
        }
        using var declined = new LoginRuntime { Decline = true };
        var cancelled = Create(declined);
        await cancelled.InitializeAsync(startAtLogin: true);
        await cancelled.MonitorRuntimeAsync();
        Check(declined.Starts == 1 && cancelled.ManagedRun is null, "Повторный запрос после отмены запуска.");
        await session.UpdateSettingsAsync(s => s with { StrategyFile = "missing.bat" });
        using var missing = new LoginRuntime();
        var noStrategy = Create(missing);
        await noStrategy.InitializeAsync(startAtLogin: true);
        Check(missing.Starts == 0 && noStrategy.State.Settings.StrategyFile == "missing.bat",
            "Вместо отсутствующей стратегии была выбрана другая.");
        Console.WriteLine("PASS Пропуск автозапуска при конфликте, отмене, неизвестном состоянии и отсутствии BAT.");
    }

    private static async Task CheckQuietLoginAsync(ZapretInstallation installation)
    {
        using var payload = typeof(WindowsStartup).Assembly.GetManifestResourceStream("Zapretiks.LoginWorker.zip")!;
        using var zip = new ZipArchive(payload);
        Check(new[] { "Zapretiks.Login.exe", "Zapretiks.Login.dll", "coreclr.dll", "hostfxr.dll",
            "Zapretiks.Login.runtimeconfig.json", "Zapretiks.Infrastructure.dll" }.All(name => zip.GetEntry(name) != null)
            && zip.Entries.All(entry => entry.Name == entry.FullName && Path.GetExtension(entry.Name) is ".exe" or ".json" or ".dll"),
            "Неполный комплект фонового запуска.");

        var inputs = LoginInputs.Read(installation.Directory);
        foreach (var item in installation.Strategies)
        {
            Check(BundledFlowseal.IsStockStrategy(installation.Directory, item.FileName), item.FileName);
            foreach (var mode in new[] { "disabled", "ws-disorder", "ws-disorder2", "ws-fake" })
            {
                var data = inputs with { Youtube = System.Text.Encoding.ASCII.GetBytes("mode=" + mode) };
                var args = BundledStartup.Arguments(installation, item.FileName, data);
                Check(!args.Contains('%') && args.Contains(@"..\lists\") && !args.Contains("cmd.exe"), item.FileName);
            }
        }
        foreach (var bad in new[] { inputs with { Youtube = "mode=unknown"u8.ToArray() },
            inputs with { Ports = "mode=all\ntcp=443&echo"u8.ToArray() }, inputs with { Lists = [] } })
        {
            try { bad.Validate(); throw new Exception("Приняты непроверенные параметры."); }
            catch (InvalidDataException) { }
        }
        using var runtime = new ElevatedRuntime(_ => throw new Exception("Тихий запуск запросил UAC."))
            { BundledDirectory = installation.Directory, RequireQuietLogin = true };
        var strategy = installation.Strategies.First().FileName;
        Check(!(await runtime.StartAsync(installation with { Directory = installation.Directory + "-external" },
            strategy)).Succeeded, "Внешний BAT не должен получать права автоматически.");
        var bat = Path.Combine(installation.Directory, strategy);
        var original = File.ReadAllBytes(bat);
        try
        {
            File.AppendAllText(bat, "\r\nrem modified");
            Check(!(await runtime.StartAsync(installation, strategy)).Succeeded, "Принят изменённый BAT.");
        }
        finally { File.WriteAllBytes(bat, original); }

        var name = LoginLocation.PipeName + ".test." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance | PipeOptions.CurrentUserOnly);
        using var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(10000);
        var token = timeout.Token;
        await Task.WhenAll(server.WaitForConnectionAsync(token), peer.ConnectAsync(token));
        var read = RuntimeWire.ReadAsync<LoginInputs>(peer, token, LoginInputs.MessageLimit);
        await RuntimeWire.WriteAsync(server, inputs, token, LoginInputs.MessageLimit);
        var received = await read;
        Check(received.Validate() == inputs.Validate() && received.Lists[0]!.SequenceEqual(inputs.Lists[0]!),
            "Данные списков изменились при передаче.");
        Console.WriteLine($"PASS Фоновый запуск. Проверено стратегий — {installation.Strategies.Count}. Проверены фильтры, передача списков и отказ для изменённых BAT.");

        // Build and inspect only an in-memory definition. Do not register tasks or prompt for elevation.
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        dynamic definition = LoginTask.Definition(scheduler);
        Check((bool)(definition.Triggers.Count == 0 && definition.Principal.LogonType == 3 &&
            definition.Principal.RunLevel == 1 && definition.Actions.Count == 1 &&
            definition.Actions[1].Path == LoginLocation.Executable &&
            string.IsNullOrEmpty((string?)definition.Actions[1].Arguments) &&
            definition.Settings.AllowDemandStart && !definition.Settings.StopIfGoingOnBatteries),
            "Ошибка в параметрах фоновой задачи.");
        Console.WriteLine("PASS Определение задачи Windows без пароля и независимых триггеров.");
    }

    private sealed class TestRegistration : IStartupRegistration
    {
        public StartupState State { get; set; }
        public bool Deny { get; set; }
        public bool Cancel { get; set; }
        public StartupState Read() => State;
        public Task SetEnabledAsync(bool enabled, bool bundled)
        {
            if (Cancel) throw new System.ComponentModel.Win32Exception(1223);
            if (Deny) throw new UnauthorizedAccessException();
            State = enabled ? StartupState.Enabled : StartupState.Disabled;
            return Task.CompletedTask;
        }
    }

    private sealed class LoginRuntime : IZapretRuntimeInspector, IZapretRuntimeController
    {
        public int Starts { get; private set; }
        public ManagedZapretRun? Current { get; private set; }
        public bool Decline { get; init; }
        public ZapretRuntimeStatus Status { get; init; } = new(ZapretRuntimeState.NotRunning);
        public Task<ZapretRuntimeStatus> InspectAsync(ZapretInstallation? installation, CancellationToken token) =>
            Task.FromResult(Current is null ? Status : new ZapretRuntimeStatus(ZapretRuntimeState.Running, 1));
        public Task<RuntimeControlResult> StartAsync(ZapretInstallation installation, string file, CancellationToken token)
        {
            Starts++;
            if (Decline) return Task.FromResult(new RuntimeControlResult(false, "Отмена") { Cancelled = true });
            Current = new(installation.Directory, file);
            return Task.FromResult(new RuntimeControlResult(true, "Запуск"));
        }
        public Task<RuntimeControlResult> StopAsync(CancellationToken token)
        {
            Current = null;
            return Task.FromResult(new RuntimeControlResult(true, "Остановка"));
        }
        public Task<RuntimeControlResult> StopExternalAsync(IReadOnlyList<ZapretProcessIdentity> targets, CancellationToken token)
            => throw new InvalidOperationException();
        public Task<RuntimeControlResult> SwitchAsync(ZapretInstallation installation, string file, CancellationToken token)
            => throw new InvalidOperationException();
        public Task<RuntimeControlResult> RestartAsync(ZapretInstallation installation, ManagedZapretRun run, CancellationToken token)
            => throw new InvalidOperationException();
        public void Dispose() => Current = null;
    }
}
