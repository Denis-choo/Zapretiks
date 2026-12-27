using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Windows.Input;
using System.Windows.Threading;
using Zapretiks.App;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private const string Address = "matchmaking.example.test";
    private const string QueuePath = "api/moderation/submissions";
    private const string TinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9vkAAAAASUVORK5CYII=";
    private sealed record PendingItem(string Id);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Укажите путь к собранному Zapretiks.CatalogServer.dll.");
            return 2;
        }
        var serverDll = Path.GetFullPath(args[0]);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var exit = 1;
        dispatcher.BeginInvoke(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("zapretiks-catalog-");
            try
            {
                await CheckStartupAsync(Path.Combine(temp.FullName, "background"));
                CheckCommentThreads();
                CheckResponsiveCards();
                await CheckSolutionEditorAsync(temp.FullName);
                await CheckPublicCatalogAsync(serverDll, temp.FullName);
                await RunAsync(serverDll, temp.FullName);
                await CheckAccountsAsync(serverDll, Path.Combine(temp.FullName, "accounts"));
                await CheckRuntimeAccessAsync(Path.Combine(temp.FullName, "runtime-access"));
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                temp.Delete(recursive: true);
            }
        });
        Dispatcher.Run();
        return exit;
    }

    private static async Task CheckPublicCatalogAsync(string serverDll, string temp)
    {
        using var server = new TestServer(serverDll, Path.Combine(temp, "direct"));
        await server.StartAsync();
        using var writerHttp = Http(server.Address);
        using var readerHttp = Http(server.Address);
        var author = new CommunityCatalogClient(writerHttp, server.AuthorKey);
        var reader = new CommunityCatalogClient(readerHttp);
        var draft = new SolutionProfile
        {
            Id = "demo-direct", Name = "Публикация", Description = "Тестовый пример", Author = "Автор",
            Version = "1.0", Source = "Тест", Category = ProfileCategory.Games,
            UpdatedAt = new(2026, 12, 1), IncludeDomains = ["fixture.example.test"]
        };
        Check(await author.SubmitAsync(draft) == SubmissionStatus.Approved, "Заявка на тестовом сервере попала в очередь.");
        var first = (await reader.LoadPublishedAsync()).Single();
        Check(await author.SubmitAsync(draft with { Version = "1.1" }) == SubmissionStatus.Approved &&
            (await reader.LoadPublishedAsync()).Single() is { Version: "1.1" } updated && updated.Id == first.Id,
            "Обновление не видно читателю.");
        Console.WriteLine("PASS Демонстрационный сервер публикует решения и обновления без очереди.");
    }

    private static async Task RunAsync(string serverDll, string temp)
    {
        // Exercise compatibility with servers opting into review of legacy import keys.
        using var server = new TestServer(serverDll, Path.Combine(temp, "server"),
            new Dictionary<string, string> { ["Catalog__ReviewKeySubmissions"] = "true" });
        await server.StartAsync();
        using var authorHttp = Http(server.Address);
        using var readerHttp = Http(server.Address);
        using var moderator = Http(server.Address);
        moderator.DefaultRequestHeaders.Authorization = new("Bearer", server.ModeratorKey);
        using var authorityCheck = new HttpRequestMessage(HttpMethod.Get, QueuePath);
        authorityCheck.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthorKey);
        using var authorQueue = await authorHttp.SendAsync(authorityCheck);
        using var publicQueue = await readerHttp.GetAsync(QueuePath);
        Check(Denied(authorQueue) && Denied(publicQueue), "Очередь модерации раскрыта автору или анонимному клиенту.");

        var authorApi = new CommunityCatalogClient(authorHttp, server.AuthorKey);
        var readerApi = new CommunityCatalogClient(readerHttp);
        var authorShell = await OpenAsync(new JsonUserStore(Path.Combine(temp, "author")), authorApi);
        var readerStore = new JsonUserStore(Path.Combine(temp, "reader"));
        var fixture = new BundledFlowseal(readerStore.DataDirectory, new FlowsealInspector()).InstallDirectory;
        var readerShell = await OpenAsync(readerStore, readerApi);
        var catalog = Page<CatalogViewModel>(readerShell, "Catalog");
        await Until(() => !catalog.IsRefreshingCommunity, "первая загрузка каталога");
        Check(catalog.Items.Count == 0 && !catalog.InstallCommand.CanExecute(null), "В новом каталоге нет тестовых карточек.");
        Execute(catalog.ResetFiltersCommand);
        var author = Page<LibraryViewModel>(authorShell, "Library");
        Execute(author.ReviewChangesCommand);
        await Until(() => author.ShowPreview && author.ClosePreviewCommand.CanExecute(null), "проверка пустой библиотеки");
        Execute(author.ClosePreviewCommand);
        Check(!author.ShowPreview && !author.HasItems, "После возврата должна открыться пустая библиотека.");
        Execute(author.CreateCommand);
        var editor = author.Editor!;
        editor.Name = "Соединение с тестовым сервером";
        editor.IncludeDomainsText = Address;
        Execute(author.SaveEditorCommand);
        await Until(() => author.SelectedItem is not null && author.IsBrowsing, "сохранение черновика");
        var draft = author.SelectedItem!.Profile;
        Check(draft.Author == "Пользователь" && draft.Version == "1.0.0", "Служебные поля нового решения не заполнены.");
        var imported = draft with { Author = "Автор импорта", Version = "2.5.0" };
        var edited = new ProfileEditorViewModel(imported).Validate();
        Check(edited.Author == imported.Author && edited.Version == imported.Version,
            "При сохранении пропали служебные поля файла.");
        await Until(() => author.SubmitCommand.CanExecute(null), "начальная проверка статуса");
        Check(author.SubmitLabel == "Опубликовать", "Неверная подпись публикации.");
        Execute(author.SubmitCommand);
        await Until(() => !string.IsNullOrEmpty(author.SubmissionMessage) && author.RefreshSubmissionsCommand.CanExecute(null), "отправка из библиотеки");
        Check(author.ShowRefreshStatus && !author.SubmitCommand.CanExecute(null), "Сразу после отправки не нужна повторная заявка.");
        var message = author.SubmissionMessage!;
        Check(message.Contains("на проверку", StringComparison.OrdinalIgnoreCase) &&
            author.LatestSubmissionStatus == SubmissionStatus.Pending, message);

        using var anonymousPost = await readerHttp.PostAsJsonAsync("api/submissions", draft);
        Check(Denied(anonymousPost), "Анонимная отправка принята.");
        var first = (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single();
        Check(await authorApi.SubmitAsync(draft) == SubmissionStatus.Pending &&
            (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single().Id == first.Id,
            "Повтор должен вернуть статус ранее созданной заявки.");
        await catalog.RefreshCommunityAsync();
        Check(!catalog.Items.Any(r => r.Title == draft.Name), "Черновик виден читателю до проверки.");
        const string feedback = "Уточните, как проверить подключение.";
        using var rejected = await moderator.PostAsJsonAsync($"{QueuePath}/{first.Id}/reject", new { reason = feedback });
        rejected.EnsureSuccessStatusCode();
        Execute(author.RefreshSubmissionsCommand);
        await Until(() => author.LatestSubmissionStatus == SubmissionStatus.Rejected, "обновление статуса заявки");
        Check(author.SubmissionMessage is null && author.RejectionReason == feedback, "Автор должен видеть пояснение в своей библиотеке.");
        Check(await authorApi.SubmitAsync(draft) == SubmissionStatus.Rejected, "Отклонённый повтор должен сохранить результат проверки.");
        Check((await readerApi.LoadPublishedAsync()).Count == 0, "Отклонённое решение попало в каталог.");
        Console.WriteLine("PASS Автор увидел статус и пояснение модератора. Заявка осталась закрытой для читателя.");

        Execute(author.EditCommand);
        author.Editor!.Description = "Проверка игрового адреса на тестовой сборке.";
        Execute(author.SaveEditorCommand);
        await Until(() => author.IsBrowsing, "сохранение исправлений");
        Check(author.SubmitCommand.CanExecute(null) && author.SubmitLabel == "Отправить повторно",
            "После исправления отклонённого решения нужна повторная отправка.");
        const string cover = TinyPng;
        var revision = author.SelectedItem!.Profile with { CoverImage = cover };
        Check(await authorApi.SubmitAsync(revision) == SubmissionStatus.Pending, "Исправленная версия должна вернуться на проверку.");
        var second = (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single();
        await DecideAsync(moderator, second.Id, "approve");
        Check(await authorApi.SubmitAsync(revision) == SubmissionStatus.Approved, "Повтор изменил статус публикации.");
        Execute(author.RefreshSubmissionsCommand);
        await Until(() => author.LatestSubmissionStatus == SubmissionStatus.Approved, "статус одобренной заявки");
        Check(author.RejectionReason is null, "У одобренной редакции осталась причина прежнего отказа.");
        server.Dispose();
        await server.StartAsync();
        Execute(catalog.RefreshCommunityCommand);
        await Until(() => catalog.Items.Any(r => r.Title == draft.Name), "карточка одобренной версии");
        var card = catalog.Items.Single(r => r.Title == draft.Name);
        Check(card.Id != draft.Id && card.Author == "Автор проверки" && !card.Profile.IsVerified &&
            card.Profile.Description == revision.Description && card.Profile.CoverImage == cover && card.Cover is not null &&
            catalog.Items.All(r => !r.IsReference), "Проверьте автора, описание, обложку и место публикации в каталоге.");
        Console.WriteLine("PASS После одобрения и перезапуска сервера каталог показывает публикацию с обложкой.");

        Execute(catalog.InstallCommand, card);
        var reader = Page<LibraryViewModel>(readerShell, "Library");
        await Until(() => reader.Items.Any(r => r.Id == card.Id), "сохранение в библиотеку читателя");
        var saved = (await readerStore.LoadAsync()).Profiles.Single();
        Check(!saved.IsEnabled && saved.Profile.Id == card.Id, "Сохранение карточки немедленно включило решение.");
        reader.SelectedItem = reader.Items.Single();
        Check(!reader.SubmitCommand.CanExecute(null), "Анонимный читатель может отправить чужую карточку.");
        Execute(reader.ToggleCommand, reader.SelectedItem);
        await Until(() => reader.CalculationProfileCount == 1, "выбор решения для предпросмотра");
        Execute(reader.ReviewChangesCommand);
        await Until(() => reader.PreviewPlan is not null, "построение предпросмотра");
        var hosts = reader.PreviewPlan!.Files.Single(f => f.FileName == "list-general-user.txt");
        var hostsFile = Path.Combine(fixture, "lists", hosts.FileName);
        Check(hosts.Additions.SequenceEqual([Address]) && !File.Exists(hostsFile),
            "Предпросмотр должен предлагать точное изменение и сохранять файлы без записи.");
        Execute(reader.ApplyCommand);
        await Until(() => reader.UndoCommand.CanExecute(null), "применение решения к встроенной сборке");
        Check((await File.ReadAllLinesAsync(hostsFile)).Contains(Address), "Адрес не появился в списках встроенной сборки.");
        Execute(reader.UndoCommand);
        await Until(() => reader.PreviewPlan is { CanApply: false, CanUndo: false } && reader.CalculationProfileCount == 0, "откат выбора и записей");
        Check(!File.Exists(hostsFile), "Откат должен восстановить исходное отсутствие файла.");
        Execute(reader.ClosePreviewCommand);
        Check(!reader.ShowPreview && reader.SelectedItem?.Id == card.Id, "Возврат из проверки потерял выбранную карточку.");
        Console.WriteLine("PASS Читатель сохранил решение, проверил адрес, применил его к встроенному Flowseal и откатил запись.");

        var update = revision with { Version = "2.0.0", IncludeDomains = ["next.example.test"] };
        Check(await authorApi.SubmitAsync(update) == SubmissionStatus.Pending, "Обновление должно пройти отдельную проверку.");
        var pendingUpdate = (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single();
        var previous = (await readerApi.LoadPublishedAsync()).Single();
        Check(previous.Id == card.Id && previous.IncludeDomains.SequenceEqual([Address]), "Новая заявка вытеснила опубликованную версию.");
        await DecideAsync(moderator, pendingUpdate.Id, "reject");
        Check((await readerApi.LoadPublishedAsync()).Single().Version == revision.Version, "Отклонение обновления сняло исходную публикацию.");
        update = update with { Description = "Уточнено назначение второго адреса." };
        Check(await authorApi.SubmitAsync(update) == SubmissionStatus.Pending, "Исправленное обновление не отправлено на проверку.");
        pendingUpdate = (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single();
        await DecideAsync(moderator, pendingUpdate.Id, "approve");
        await catalog.RefreshCommunityAsync();
        var updatedCard = catalog.Items.Single(r => r.Id == card.Id);
        Check(updatedCard.Profile.Version == update.Version && updatedCard.Profile.IncludeDomains.SequenceEqual(update.IncludeDomains)
            && (await readerStore.LoadAsync()).Profiles.Single().Profile.IncludeDomains.SequenceEqual([Address]),
            "Одобренное обновление должно изменить ту же карточку и сохранить локальный выбор читателя.");
        reader.SelectedItem = reader.Items.Single();
        Check(reader.PublicationLink == "Посмотреть обновление", "Библиотека не показала изменение опубликованной версии.");
        Execute(reader.OpenCatalogCommand, reader.SelectedItem);
        Check(readerShell.CurrentPage == catalog && catalog.IsDetailOpen && catalog.SelectedItem?.Id == updatedCard.Id,
            "Переход из библиотеки открыл другую карточку.");
        Check(!readerShell.TryNavigateAdjacent(1) && readerShell.CurrentPage == catalog, "Колесо сменило раздел под карточкой.");
        await Until(() => catalog.ApplySolutionCommand.CanExecute(null), "план обновления в каталоге");
        Execute(catalog.ApplySolutionCommand);
        await Until(() => catalog.ShowRestore && catalog.RestoreSolutionCommand.CanExecute(null), "установка из каталога");
        var installed = (await readerStore.LoadAsync()).Profiles.Single();
        Check(installed.IsEnabled && installed.Profile.Version == update.Version &&
            (await File.ReadAllLinesAsync(hostsFile)).Contains("next.example.test"), "Обновление не применило новую редакцию.");
        Check(reader.PublicationLink == "Открыть в каталоге", "После установки библиотека снова предлагает обновление.");
        Execute(catalog.RestoreSolutionCommand);
        await Until(() => !catalog.ShowRestore && catalog.ApplySolutionCommand.CanExecute(null), "откат из каталога");
        var restored = (await readerStore.LoadAsync()).Profiles.Single();
        Check(!restored.IsEnabled && restored.Profile.Version == revision.Version && !File.Exists(hostsFile),
            "Версия, выбор и файлы должны восстановиться вместе.");
        catalog.IsDetailOpen = false;
        Check(readerShell.CanNavigateWithWheel && reader.PublicationLink == "Посмотреть обновление",
            "После отката не восстановился переход к доступному обновлению.");
        Console.WriteLine("PASS Переход к обновлению из библиотеки и блокировка смены раздела под открытым решением.");
        Console.WriteLine("PASS Установка из карточки и возврат старой редакции, выбора и списков.");
        Console.WriteLine("PASS Проверка и отклонение обновления сохранили прежнюю публикацию. Одобрение обновило ту же карточку.");

        await CheckServerAdministrationAsync(server, temp, update);
        server.Dispose();
        var offlineShell = await OpenAsync(readerStore, readerApi);
        var offlineCatalog = Page<CatalogViewModel>(offlineShell, "Catalog");
        await Until(() => !offlineCatalog.IsRefreshingCommunity, "офлайн-каталог");
        Check(offlineCatalog.Items.Count == 0 && Page<LibraryViewModel>(offlineShell, "Library").Items.Single().Id == card.Id,
            "При отключённом сервере сохранённые решения должны оставаться в библиотеке.");
        Console.WriteLine("PASS Сохранённая библиотека доступна после перезапуска клиента офлайн.");
    }

    private static async Task<ShellViewModel> OpenAsync(JsonUserStore store, ICommunityCatalog api)
    {
        var inspector = new FlowsealInspector();
        var session = new Session(store, inspector, new DesktopDialogs(), new LocalLog(store.DataDirectory),
            new FlowsealRuntimeInspector(), new FlowsealRuntimeController(), new BundledFlowseal(store.DataDirectory, inspector));
        var shell = new ShellViewModel(session, new EmbeddedCatalogService(), new JsonProfileTransfer(),
            new FlowsealConfigurationEditor(store.DataDirectory), api);
        await shell.InitializeAsync();
        return shell;
    }

    private static T Page<T>(ShellViewModel shell, string name) where T : ViewModel
    {
        Execute(shell.NavigateCommand, name);
        return (T)shell.CurrentPage;
    }

    private static void Execute(ICommand command, object? parameter = null)
    {
        Check(command.CanExecute(parameter), "Ожидаемое действие недоступно в клиенте.");
        command.Execute(parameter);
    }

    private static HttpClient Http(Uri address) => new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = address, Timeout = TimeSpan.FromSeconds(4) };

    private static bool Denied(HttpResponseMessage result) => result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static async Task DecideAsync(HttpClient client, string id, string action)
    {
        using var response = await client.PostAsync($"{QueuePath}/{id}/{action}", null);
        response.EnsureSuccessStatusCode();
    }

    private static async Task Until(Func<bool> satisfied, string stage)
    {
        var time = Stopwatch.StartNew();
        while (!satisfied())
        {
            if (time.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(stage);
            await Task.Delay(20);
        }
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
