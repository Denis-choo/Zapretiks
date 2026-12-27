using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security;
using System.Net.Http;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App;

public partial class App : Application
{
    private IZapretRuntimeController? runtimeController;
    private DispatcherTimer? runtimeMonitor;
    private HttpClient? catalogHttp;
    private ClientInstance? instance;
    private TrayIcon? tray;
    private ShellViewModel? shell;
    private bool exiting;
    private bool explainedTray;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == LoginTask.SetupArgument)
        {
            Shutdown(LoginTask.Setup(e.Args));
            return;
        }
        if (e.Args.FirstOrDefault() == RuntimeChannel.WorkerArgument)
        {
            Shutdown(await RuntimeChannel.RunWorkerAsync(e.Args));
            return;
        }
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        var dataDirectory = Environment.GetEnvironmentVariable("ZAPRETIKS_DATA_DIRECTORY");
#if DEBUG
        dataDirectory ??= Environment.GetEnvironmentVariable("ZAPRETIKS_TEST_DATA");
#endif
        var store = new JsonUserStore(dataDirectory);
        var log = new LocalLog(store.DataDirectory);
        var registration = dataDirectory is null ? new WindowsStartup() : null;
        var startAtLogin = e.Args.Contains(WindowsStartup.Argument);
        var quietLogin = startAtLogin && e.Args.Contains(WindowsStartup.Quiet);
        try
        {
            // Ignore an old logon command after a portable copy was moved or disabled.
            if (startAtLogin && registration?.MatchesStartup(quietLogin) != true)
            {
                Shutdown();
                return;
            }
            instance = new ClientInstance(store.DataDirectory, startAtLogin);
            if (!instance.IsFirst)
            {
                Shutdown();
                return;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or WaitHandleCannotBeOpenedException)
        {
            log.Write(error);
            if (!startAtLogin)
                DesktopDialogs.ShowStartupError();
            Shutdown(1);
            return;
        }

        var inspector = new FlowsealInspector();
        var bundle = new BundledFlowseal(store.DataDirectory, inspector);
        runtimeController = !quietLogin && FlowsealRuntimeController.IsElevated
            ? new FlowsealRuntimeController()
            : new ElevatedRuntime
            {
                BundledDirectory = bundle.InstallDirectory,
                RequireQuietLogin = quietLogin,
                QuietEnabled = () => registration?.MatchesStartup(quiet: true) == true
            };
        var services = new Session(store, inspector, new DesktopDialogs(), log,
            new FlowsealRuntimeInspector(), runtimeController, bundle);
        var community = ConfigureCommunityCatalog(out var configurationNotice);
        var demo = community is not null && dataDirectory is not null && e.Args.Contains("--catalog-demo");
        if (dataDirectory is null && community is { UsesTatNet: true })
            community.RestoreFrom(new WindowsCatalogSession(store.DataDirectory, catalogHttp!.BaseAddress!));

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new MainWindow();
        if (demo)
            MainWindow.Title = community!.CanSubmit ? "Zapretiks (автор)" : "Zapretiks (читатель)";
        else
        {
            try
            {
                tray = new TrayIcon(services, ShowWindow, ShowSettings, ExitFromTray);
                tray.Show();
            }
            catch (Exception error)
            {
                // Never leave a hidden client without a tray icon.
                tray?.Dispose();
                tray = null;
                log.Write(error);
                if (quietLogin)
                {
                    Shutdown(1);
                    return;
                }
            }
        }
        shell = new ShellViewModel(services, new EmbeddedCatalogService(), new JsonProfileTransfer(),
            new FlowsealConfigurationEditor(store.DataDirectory), community, registration, tray is not null);
        MainWindow.DataContext = shell;
        MainWindow.Closing += WindowClosing;
        instance.Listen(Dispatcher, ShowWindow);
        services.Notification += BackgroundNotification;

        if (!startAtLogin || tray is null)
            MainWindow.Show();
        await shell.InitializeAsync(startAtLogin);
        if (runtimeController is ElevatedRuntime elevated) elevated.RequireQuietLogin = false;
        if (exiting || Dispatcher.HasShutdownStarted) return;
        if (startAtLogin && MainWindow.IsVisible) shell.WindowOpened();
        if (demo)
            shell.NavigateCommand.Execute(community!.CanSubmit ? "Library" : "Catalog");
        if (configurationNotice is not null)
            services.Notify(configurationNotice, NotificationKind.Warning);

        runtimeMonitor = new DispatcherTimer(DispatcherPriority.Background);
        runtimeMonitor.Tick += async (_, _) => await services.MonitorRuntimeAsync();
        void SetInterval() => runtimeMonitor.Interval = TimeSpan.FromSeconds(MainWindow.IsVisible ? 2 : 10);
        MainWindow.IsVisibleChanged += (_, _) => SetInterval();
        SetInterval();
        runtimeMonitor.Start();
    }

    private void ShowWindow()
    {
        if (exiting || Dispatcher.HasShutdownStarted || shell is null) return;
        var hidden = !MainWindow.IsVisible;
        if (hidden) MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized)
            MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
        if (hidden) shell.WindowOpened();
    }

    private void ShowSettings()
    {
        ShowWindow();
        shell?.NavigateCommand.Execute("Settings");
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (exiting || shell?.Startup.CloseToTray != true) return;
        e.Cancel = true;
        MainWindow.Hide();
        if (explainedTray) return;
        explainedTray = true;
        tray?.Notify("Zapretiks свёрнут в трей. Нажмите значок, чтобы вернуть окно.");
    }

    private void BackgroundNotification(string message, NotificationKind kind)
    {
        if (!exiting && tray is not null && !MainWindow.IsVisible && kind != NotificationKind.Success)
            tray.Notify(message, kind is NotificationKind.Error or NotificationKind.Warning);
    }

    private void ExitFromTray()
    {
        exiting = true;
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel) exiting = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        runtimeMonitor?.Stop();
        tray?.Dispose();
        catalogHttp?.Dispose();
        runtimeController?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }

    private CommunityCatalogClient? ConfigureCommunityCatalog(out string? notice)
    {
        notice = null;
        var configuredUrl = Environment.GetEnvironmentVariable("ZAPRETIKS_CATALOG_URL")?.Trim();
        var url = configuredUrl ?? TatNetCatalog.Url;
        var token = configuredUrl is null ? null : Environment.GetEnvironmentVariable("ZAPRETIKS_AUTHOR_TOKEN");
        // The author credential belongs to this client. Launched strategies inherit the process environment.
        Environment.SetEnvironmentVariable("ZAPRETIKS_AUTHOR_TOKEN", null);
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            !CommunityCatalogClient.IsSupportedEndpoint(uri))
        {
            notice = "Проверьте адрес сервера в ZAPRETIKS_CATALOG_URL. Сохранённые решения доступны в библиотеке.";
            return null;
        }
        if (token is not null && !CommunityPublication.IsValidKey(token))
        {
            notice = "Проверьте ключ автора в ZAPRETIKS_AUTHOR_TOKEN. Каталог доступен для просмотра.";
            token = null;
        }
        catalogHttp = uri.AbsoluteUri == TatNetCatalog.Url
            ? TatNetCatalog.CreateClient()
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = uri };
        return new CommunityCatalogClient(catalogHttp, uri.AbsoluteUri == TatNetCatalog.Url ? null : token);
    }
}
