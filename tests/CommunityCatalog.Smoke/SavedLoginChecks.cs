using System.IO;
using System.Net.Http;
using System.Text;
using Zapretiks.App;
using Zapretiks.App.ViewModels;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private static async Task CheckSavedLoginAsync(string directory, WindowsCatalogSession storage, Uri url,
        string email, string password)
    {
        var root = Path.Combine(directory, "desktop");
        var persisted = storage.Read() ?? throw new Exception("После входа сессия не сохранилась.");
        var file = Directory.GetFiles(root, "catalog-account*.dat").Single();
        var bytes = File.ReadAllBytes(file);
        foreach (var secret in new[] { email, password, persisted.Token })
            Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, "Данные входа в открытом виде.");
        Check(new WindowsCatalogSession(root, new Uri("https://other.example.test/")).Read() is null,
            "Сеанс открыт для другого сервера.");
        using var http = Http(url);
        var reopened = new CommunityCatalogClient(http);
        reopened.RestoreFrom(new WindowsCatalogSession(root, url));
        var shell = await OpenAsync(new JsonUserStore(root), reopened);
        Check(shell.Account.SignedIn && shell.Account.Nickname == persisted.Account.Nickname &&
            shell.Account.Email == email && !shell.Account.ShowSignIn && !shell.Account.HasError,
            "При повторном запуске не восстановлен профиль.");
        await reopened.RefreshAccountAsync();
        var library = Page<LibraryViewModel>(shell, "Library");
        Execute(library.CreateCommand);
        var editor = library.Editor!;
        editor.Name = "Сервер";
        editor.IncludeDomainsText = "server.example.test";
        Check(editor.Validate().Author == persisted.Account.Nickname, "Ник автора не заполнен автоматически.");
        Console.WriteLine("PASS Повторное открытие, профиль и автор решения, изоляция сохранённого входа.");

        // Use another ticket so the main scenario can continue with the original session.
        var temp = new WindowsCatalogSession(Path.Combine(directory, "other"), url);
        var api = new CommunityCatalogClient(http);
        api.RestoreFrom(temp);
        await api.LoginAsync(new(email, password));
        using var offline = new HttpClient(new UnreachableCatalog()) { BaseAddress = url };
        var disconnected = new CommunityCatalogClient(offline);
        disconnected.RestoreFrom(temp);
        try { await disconnected.RefreshAccountAsync(); }
        catch (HttpRequestException) { }
        Check(disconnected.Account?.Email == email && temp.Read() is not null, "Офлайн-сбой сбросил учётную запись.");
        try { await disconnected.LogOutAsync(); }
        catch (HttpRequestException) { }
        Check(disconnected.Account is null && temp.Read() is null, "Офлайн-выход не удалил билет.");

        await api.LoginAsync(new(email, password));
        var invalidated = new CommunityCatalogClient(http);
        var other = Path.Combine(directory, "revoked");
        var mirror = new WindowsCatalogSession(other, url);
        mirror.Write(temp.Read());
        invalidated.RestoreFrom(mirror);
        await api.LogOutAsync();
        Check(temp.Read() is null, "Явный выход оставил сохранённый билет.");
        try { await invalidated.RefreshAccountAsync(); }
        catch (UnauthorizedAccessException) { }
        Check(invalidated.Account is null && mirror.Read() is null, "Сервер отозвал ранее сохранённую сессию.");
        File.WriteAllBytes(Path.Combine(other, "catalog-account.v1.dat"), [1, 2, 3]);
        Check(mirror.Read() is null, "Повреждённая сессия принята.");
        Console.WriteLine("PASS Работа офлайн, выход, отзыв сеанса и повреждённый файл входа.");
    }

    private sealed class UnreachableCatalog : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new HttpRequestException("Нет сети.");
    }
}
