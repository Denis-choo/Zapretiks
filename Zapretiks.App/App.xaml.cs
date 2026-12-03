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
    private readonly FlowsealRuntimeController runtimeController = new();
    private DispatcherTimer? runtimeMonitor;
    private HttpClient? catalogHttp;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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
        var services = new Session(store, inspector, new DesktopDialogs(), new LocalLog(store.DataDirectory),
            new FlowsealRuntimeInspector(), runtimeController, new BundledFlowseal(store.DataDirectory, inspector));
        var community = ConfigureCommunityCatalog(out var configurationNotice);
        var shell = new ShellViewModel(services, new EmbeddedCatalogService(), new JsonProfileTransfer(),
            new FlowsealConfigurationEditor(store.DataDirectory), new SteamScanner(), community);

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
        runtimeMonitor.Tick += (_, _) => services.CheckManagedRun();
        runtimeMonitor.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        runtimeMonitor?.Stop();
        catalogHttp?.Dispose();
        runtimeController.Dispose();
        base.OnExit(e);
    }

    private CommunityCatalogClient? ConfigureCommunityCatalog(out string? notice)
    {
        notice = null;
        var url = Environment.GetEnvironmentVariable("ZAPRETIKS_CATALOG_URL")?.Trim();
        var token = Environment.GetEnvironmentVariable("ZAPRETIKS_AUTHOR_TOKEN");
        // The author credential belongs to this client. Launched strategies inherit the process environment.
        Environment.SetEnvironmentVariable("ZAPRETIKS_AUTHOR_TOKEN", null);
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            !CommunityCatalogClient.IsSupportedEndpoint(uri))
        {
            notice = "Проверьте адрес сервера в ZAPRETIKS_CATALOG_URL. Пока доступен встроенный каталог.";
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
