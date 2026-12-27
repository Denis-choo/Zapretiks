using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Zapretiks.App.ViewModels;
using Zapretiks.CatalogServer;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private static async Task CheckAccountsAsync(string serverDll, string directory)
    {
        const string adminEmail = "owner@example.test", readerEmail = "reader@example.test", authorEmail = "maker@example.test";
        const string original = "first123", replacement = "второй12";
        const string configPrefix = "Catalog__Accounts__";
        Directory.CreateDirectory(directory);
        var fixtureConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Fixture:AdminEmail"] = adminEmail,
            ["Fixture:AdminPassword"] = original,
            ["Fixture:AdminNickname"] = "Автор проекта"
        }).Build().GetSection("Fixture");
        var identities = new AccountStore(directory, fixtureConfig);
        var authorCode = identities.IssueCode(authorEmail, reset: false).Code;
        Check(authorCode.Length == 6 && authorCode.All(char.IsAsciiDigit) && identities.Login(new(authorEmail, original)) is null,
            "Регистрация должна ждать шестизначный код и ограничивать повторную отправку.");
        CheckCooldown(authorEmail, false);
        ExpectBadCode(() => identities.Register(new(authorEmail, authorCode == "000000" ? "999999" : "000000", original, "Участник")));
        ExpectPasswordError(() => identities.Register(new(authorEmail, authorCode, "1234567", "Участник")));
        ExpectPasswordError(() => identities.Register(new(authorEmail, authorCode, new string('a', 129), "Участник")));
        var authorSession = identities.Register(new(authorEmail, authorCode, original, "Участник"));
        ExpectDuplicate(() => identities.Register(new(authorEmail, authorCode, original, "Участник")));
        ExpectDuplicate(() => identities.IssueCode("  OWNER@EXAMPLE.TEST ", reset: false));
        ExpectDuplicate(() => identities.IssueCode(adminEmail, reset: false));
        var wrongReset = identities.IssueCode(readerEmail, reset: true);
        Check(!wrongReset.MatchesPurpose && !AccountEndpoints.MessageBody(wrongReset).Contains(wrongReset.Code),
            "Запрос восстановления для неизвестной почты не должен выдавать рабочий код.");
        CheckCooldown(readerEmail, true);
        var readerCode = identities.IssueCode(readerEmail, reset: false).Code;
        identities.Register(new(readerEmail, readerCode, original, "Читатель"));
        var reset = identities.IssueCode(authorEmail, reset: true).Code;
        ExpectPasswordError(() => identities.ResetPassword(new(authorEmail, reset, "1234567")));
        identities.ResetPassword(new(authorEmail, reset, replacement));
        Check(identities.Authenticate(authorSession.Token) is null && identities.Login(new(authorEmail, original)) is null &&
            identities.Login(new(authorEmail, replacement)) is not null, "Смена пароля завершает старые сессии.");
        Check(!File.ReadAllText(Path.Combine(directory, "accounts.json")).Contains(replacement, StringComparison.Ordinal),
            "На диске должен храниться хеш, а не пароль.");
        Console.WriteLine("PASS Шестизначные коды, одноразовое подтверждение и восстановление пароля.");

        using var server = new TestServer(serverDll, directory, new Dictionary<string, string> { [configPrefix + "AdminEmail"] = adminEmail });
        await server.StartAsync();
        using var ownerHttp = Http(server.Address);
        using var writerHttp = Http(server.Address);
        using var voterHttp = Http(server.Address);
        var owner = new CommunityCatalogClient(ownerHttp);
        var author = new CommunityCatalogClient(writerHttp);
        var reader = new CommunityCatalogClient(voterHttp);
        var storage = new Zapretiks.App.WindowsCatalogSession(Path.Combine(directory, "desktop"), server.Address);
        reader.RestoreFrom(storage);
        var shell = await OpenAsync(new JsonUserStore(Path.Combine(directory, "desktop")), reader);
        var form = Page<AccountViewModel>(shell, "Account");
        Check(!await form.SendCodeAsync(readerEmail, reset: false) && form.EmailAlreadyRegistered &&
            form.Message == "Этот адрес уже зарегистрирован." && form.RetryAfter is null,
            "При повторной регистрации клиент должен предложить вход без запроса SMTP и таймера.");
        using var duplicate = await voterHttp.PostAsJsonAsync("api/account/registration-code", new AccountEmail(readerEmail));
        Check(duplicate.StatusCode == HttpStatusCode.Conflict, "Занятая почта должна вернуть 409 до подготовки письма.");
        Check(!await form.RegisterAsync(readerEmail, "000000", original, "Участник") && form.EmailAlreadyRegistered,
            "Если аккаунт создан после запроса кода, форма должна предложить вход.");
        Check(!await form.SignInAsync(readerEmail, "1234567") && !form.EmailAlreadyRegistered && form.Message == AccountPasswordPolicy.Error,
            "Вход с коротким паролем должен показать ограничение длины.");
        Console.WriteLine("PASS Пароли от восьми символов и повторная регистрация без письма.");
        Check(!await form.SignInAsync(readerEmail, "wrongpass") && form.HasError && !form.SignedIn &&
            form.Message == "Неверная почта или пароль.", "Форма должна показать отказ при входе.");
        Check(!await form.SignInAsync("invalid", original) && form.HasError &&
            form.Message == "Проверьте адрес электронной почты.", "Форма должна показать ошибку адреса.");
        Check(await form.SignInAsync(readerEmail, original) && !form.HasError && form.Message.Length == 0,
            "После исправления пароля форма должна выполнить вход и убрать ошибку.");
        var filterView = Page<CatalogViewModel>(shell, "Catalog");
        Check(Page<AccountViewModel>(shell, "Account").SignedIn, "При переходе на другую страницу вход должен сохраняться.");
        await Until(() => !form.Busy, "загрузка профиля");
        Console.WriteLine("PASS Форма входа показывает ошибки 400 и 401 и сохраняет сеанс при навигации.");
        var savedName = form.DisplayName;
        Execute(form.BeginEditCommand);
        form.Nickname = "Черновик";
        Check(form.IsEditing && form.HasChanges && form.DisplayName == savedName && form.SaveProfileCommand.CanExecute(null),
            "До сохранения в шапке должен оставаться прежний ник.");
        Execute(form.CancelEditCommand);
        Check(!form.IsEditing && form.Nickname == savedName && !form.HasChanges,
            "При отмене нужно восстановить сохранённый профиль.");
        filterView.SearchText = "example";
        filterView.DateFilterIndex = 1;
        filterView.RatingFilterIndex = 1;
        Check(filterView.ActiveFilters == 2, "Счётчик должен учитывать оба дополнительных фильтра.");
        Execute(filterView.ResetExtraFiltersCommand);
        Check(filterView.ActiveFilters == 0 && filterView.SearchText == "example",
            "Сброс дополнительных фильтров должен сохранить текст поиска.");
        Execute(filterView.ResetFiltersCommand);
        Console.WriteLine("PASS Отмена правки профиля и сброс дополнительных фильтров с сохранением поиска.");
        await CheckSavedLoginAsync(directory, storage, server.Address, readerEmail, original);
        await owner.LoginAsync(new(adminEmail, original));
        await author.LoginAsync(new(authorEmail, replacement));
        Check(owner.CanPublishDirectly && author.CanPublishDirectly && reader.CanPublishDirectly &&
            owner.Account!.IsAdministrator && !author.Account!.IsAdministrator && !reader.Account!.IsAdministrator,
            "Только заданная почта получает права администратора.");
        using var requestCode = await voterHttp.PostAsJsonAsync("api/account/registration-code", new AccountEmail("new@example.test"));
        Check(requestCode.StatusCode == HttpStatusCode.ServiceUnavailable, "Без SMTP сервер не должен имитировать отправку письма.");

        var picture = TinyPng;
        await author.UpdateProfileAsync(new("Участник 2", picture));
        var publicPerson = await author.LoadAuthorAsync(author.Account!.Id);
        Check(publicPerson is { Nickname: "Участник 2" } && publicPerson.Avatar == picture && !publicPerson.IsProjectAuthor,
            "Аватар и ник должны быть видны в публичном профиле.");

        var draft = new SolutionProfile
        {
            Id = "fixture-rated", Name = "Подключение к стенду", Description = "Локальный тест каталога",
            Author = "Автор проекта", Version = "1.0", Source = "Тест", Category = ProfileCategory.Games,
            UpdatedAt = new(2026, 12, 1), IncludeDomains = ["fixture.example.test"], CoverImage = picture
        };
        Check(await author.SubmitAsync(draft) == SubmissionStatus.Approved &&
            await author.SubmitAsync(draft) == SubmissionStatus.Approved && (await owner.LoadReviewQueueAsync()).Count == 0,
            "Публикации пользователей должны появляться сразу, повтор не создаёт дубликат.");
        await DenyQueueAsync(author);
        var publication = (await reader.LoadPublishedAsync()).Single();
        Check(publication.Author == "Участник 2", "Ник должен определяться аккаунтом, а не полем в заявке.");
        await reader.RateAsync(publication.Id, 2);
        await reader.RateAsync(publication.Id, 5);
        var rated = (await reader.LoadMetadataAsync()).Single();
        Check(rated is { Rating: 5, RatingCount: 1, IsProjectAuthor: false }, "Новая оценка должна заменять предыдущую.");
        await author.UpdateProfileAsync(new("Участник 3", picture));
        var update = draft with { Description = "Обновлённое описание", CoverImage = null, Version = "1.1" };
        Check(await author.SubmitAsync(update) == SubmissionStatus.Approved &&
            (await reader.LoadPublishedAsync()).Single().Version == "1.1", "Изменения должны сразу появиться в каталоге.");
        var edited = (await author.LoadMyPublicationsAsync()).Single();
        Check(edited.LocalId == draft.Id && edited.Solution.Id == publication.Id && edited.Solution.Description == update.Description &&
            edited.Solution.CoverImage is null && (await reader.LoadMetadataAsync()).Single().Rating == 5,
            "Редактирование сохраняет идентификатор и оценки.");
        Check(await owner.SubmitAsync(draft with { Name = "Решение владельца" }) == SubmissionStatus.Approved &&
            (await reader.LoadMetadataAsync()).Single(row => row.IsProjectAuthor).AuthorId == owner.Account!.Id,
            "Пометка «От автора» должна исходить только от аккаунта владельца.");
        try
        {
            await author.RemovePublicationAsync(publication.Id);
            throw new InvalidOperationException("Обычный пользователь смог удалить публикацию.");
        }
        catch (UnauthorizedAccessException) { }
        await owner.RemovePublicationAsync(publication.Id);
        Check((await reader.LoadPublishedAsync()).Count == 1 && (await author.LoadMyPublicationsAsync()).Single().Status == "removed",
            "Удаление администратором должно скрыть карточку и показать статус автору.");
        Check(await author.SubmitAsync(draft with { Id = "second-test" }) == SubmissionStatus.Approved, "Третья публикация отклонена.");
        try
        {
            await author.SubmitAsync(draft with { Id = "fourth-test" });
            throw new Exception("Превышен лимит публикаций.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Слишком много публикаций")) { }
        await owner.LogOutAsync();
        await DenyQueueAsync(owner);
        Console.WriteLine("PASS Аккаунты, авторская отметка, редактирование, оценки и права модерации через API.");

        void CheckCooldown(string email, bool reset)
        {
            try { identities.IssueCode(email, reset); }
            catch (CodeCooldownException cooldown) when (cooldown.Seconds is > 0 and <= 60) { return; }
            throw new InvalidOperationException("Повторную отправку письма нужно ограничивать.");
        }

        static async Task DenyQueueAsync(CommunityCatalogClient client)
        {
            try
            {
                await client.LoadReviewQueueAsync();
                throw new InvalidOperationException("Очередь доступна без прав администратора.");
            }
            catch (Exception error) when (error is UnauthorizedAccessException || error.Message == "Войдите в аккаунт.") { }
        }

        static void ExpectPasswordError(Action action)
        {
            try { action(); }
            catch (InvalidDataException error) when (error.Message == AccountPasswordPolicy.Error) { return; }
            throw new InvalidOperationException("Не проверена длина пароля.");
        }

        static void ExpectDuplicate(Action action)
        {
            try { action(); }
            catch (EmailAlreadyRegisteredException) { return; }
            throw new InvalidOperationException("При повторной регистрации нельзя создавать новый код.");
        }

        static void ExpectBadCode(Func<CatalogLogin> register)
        {
            try { register(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Код принят ошибочно.");
        }
    }
}
