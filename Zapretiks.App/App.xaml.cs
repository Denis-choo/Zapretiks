using System.Globalization;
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
    private const string DefaultCatalogUrl = "https://back-feather.vps.ktk-45.ru/zapretiks/";
    private IZapretRuntimeController? runtimeController;
    private DispatcherTimer? runtimeMonitor;
    private HttpClient? catalogHttp;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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
        var inspector = new FlowsealInspector();
        runtimeController = FlowsealRuntimeController.IsElevated ? new FlowsealRuntimeController() : new ElevatedRuntime();
        var services = new Session(store, inspector, new DesktopDialogs(), new LocalLog(store.DataDirectory),
            new FlowsealRuntimeInspector(), runtimeController, new BundledFlowseal(store.DataDirectory, inspector));
        var community = ConfigureCommunityCatalog(out var configurationNotice);
        var shell = new ShellViewModel(services, new EmbeddedCatalogService(), new JsonProfileTransfer(),
            new FlowsealConfigurationEditor(store.DataDirectory), community);

        MainWindow = new MainWindow { DataContext = shell };
        var demo = community is not null && dataDirectory is not null && e.Args.Contains("--catalog-demo");
        if (demo)
            MainWindow.Title = community!.CanSubmit ? "Zapretiks — Автор" : "Zapretiks — Читатель";
        MainWindow.Show();
        await shell.InitializeAsync();
        if (demo)
            shell.NavigateCommand.Execute(community!.CanSubmit ? "Library" : "Catalog");
        if (configurationNotice is not null)
            services.Notify(configurationNotice, NotificationKind.Warning);
        runtimeMonitor = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        runtimeMonitor.Tick += async (_, _) => await services.MonitorRuntimeAsync();
        runtimeMonitor.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        runtimeMonitor?.Stop();
        catalogHttp?.Dispose();
        runtimeController?.Dispose();
        base.OnExit(e);
    }

    private CommunityCatalogClient? ConfigureCommunityCatalog(out string? notice)
    {
        notice = null;
        var configuredUrl = Environment.GetEnvironmentVariable("ZAPRETIKS_CATALOG_URL")?.Trim();
        var url = configuredUrl ?? DefaultCatalogUrl;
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
        catalogHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = uri };
        return new CommunityCatalogClient(catalogHttp, token);
    }
}
