using System.ComponentModel;
using Zapretiks.App;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private static async Task CheckRuntimeAccessAsync(string directory)
    {
        var store = new JsonUserStore(directory);
        var inspector = new FlowsealInspector();
        var runtime = new RestrictedProcessInspector();
        var prompts = 0;
        using var controller = new ElevatedRuntime(_ =>
        {
            prompts++;
            throw new Win32Exception(1223);
        });
        var session = new Session(store, inspector, new DesktopDialogs(), new LocalLog(directory),
            runtime, controller, new BundledFlowseal(directory, inspector));
        await session.InitializeAsync();
        Check(prompts == 1 && session.CanRequestAccess && !session.StartCommand.CanExecute(null),
            "При отказе UAC запуск второй копии должен быть заблокирован.");
        await session.MonitorRuntimeAsync();
        await session.MonitorRuntimeAsync();
        Check(prompts == 1 && session.AccessRequestMessage == "Запрос прав отменён.",
            "Фоновый опрос повторил UAC или потерял причину отказа.");

        Execute(session.RefreshStatusCommand);
        await Until(() => !session.IsCheckingStatus && prompts == 2, "повторный запрос доступа");
        runtime.Denied = false;
        await session.MonitorRuntimeAsync();
        Check(!session.CanRequestAccess && session.AccessRequestMessage is null && session.StartCommand.CanExecute(null),
            "После завершения недоступного процесса запуск должен снова стать доступным.");
        runtime.Denied = true;
        await session.MonitorRuntimeAsync();
        Check(prompts == 2 && session.CanRequestAccess && session.RefreshStatusCommand.CanExecute(null),
            "Новый недоступный процесс должен предложить проверку без фонового запроса UAC.");
        Console.WriteLine("PASS Отказ UAC, ручная повторная проверка и фоновый опрос состояния zapret.");
    }

    private sealed class RestrictedProcessInspector : IZapretRuntimeInspector
    {
        public bool Denied { get; set; } = true;

        public Task<ZapretRuntimeStatus> InspectAsync(ZapretInstallation? installation,
            CancellationToken cancellationToken = default) => Task.FromResult(Denied
            ? new ZapretRuntimeStatus(ZapretRuntimeState.Unknown, UnresolvedProcessCount: 1, AccessDeniedProcessCount: 1)
            : new ZapretRuntimeStatus(ZapretRuntimeState.NotRunning));
    }
}
