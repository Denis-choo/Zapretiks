using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static class TatNetTests
{
    private static void Expect(bool value)
    {
        if (!value) throw new InvalidOperationException("Неверное состояние клиента Татнета.");
    }

    private sealed class Transport(Func<JsonElement, object> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Expect(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/rest/v1/rpc/zapretiks_api");
            Expect(request.Headers.Authorization is null && request.Headers.GetValues("apikey").Single().StartsWith("sb_publishable_"));
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response(data)) };
        }
    }

    public static async Task GatewayAndCache()
    {
        var dir = Directory.CreateTempSubdirectory("zapretiks-cache-");
        try
        {
            var id = "community-" + Guid.NewGuid().ToString("N");
            var snapshot = new
            {
                solutions = new[] { new
                {
                    id, name = "Тест", description = "Проверка", author = "Автор", version = "1.0",
                    source = CommunityPublication.Source, category = "games", updatedAt = "2026-02-02",
                    includeDomains = new[] { "catalog.example.test" }
                }},
                metadata = new[] { new CatalogPublicationInfo(id,Guid.NewGuid(),"Автор",false,null,null,0) }
            };
            using var online = TatNetCatalog.CreateClient(new Transport(body =>
            {
                Expect(body.GetProperty("route").GetString() == "api/catalog/feed" &&
                    body.GetProperty("session_id").ValueKind == JsonValueKind.Null);
                return new { status = 200, body = snapshot };
            }));
            var fresh = await new CommunityCatalogClient(online).LoadSnapshotAsync(dir.FullName);
            Expect(!fresh.Offline && fresh.Snapshot.Solutions.Single().Id == id);
            var example = fresh.Snapshot.Solutions.Single() with { Name="Fall Guys", Description="Вход в Epic Games" };
            Expect(CatalogSearch.Matches(example, "Автор", "фолл гайс") && CatalogSearch.Matches(example, "Автор", "Epic вход"));
            Expect(!CatalogSearch.Matches(example, "Автор", "Twitch"));
            using var offline = TatNetCatalog.CreateClient(new Transport(_ => throw new HttpRequestException()));
            var api = new CommunityCatalogClient(offline);
            var cached = await api.LoadSnapshotAsync(dir.FullName);
            Expect(cached.Offline && cached.Snapshot.Metadata.Single().Id == id);
            var file = dir.GetFiles().Single().FullName;
            await File.WriteAllTextAsync(file, """{"solutions":[],"metadata":[null]}""");
            try { await api.LoadSnapshotAsync(dir.FullName); throw new Exception("Принята повреждённая копия."); }
            catch (InvalidDataException) { }
        }
        finally { dir.Delete(true); }
    }

    public static async Task Accounts()
    {
        var email = "test@example.test";
        var rules = Guid.NewGuid();
        var publicId = "community-" + Guid.NewGuid().ToString("N");
        var token = new string('b', 64);
        using var http = TatNetCatalog.CreateClient(new Transport(body =>
        {
            var route = body.GetProperty("route").GetString();
            if (route == "api/account/registration-code") return new { status = 409, body = new { error = "занято" } };
            if (route == "api/account/reset-code") return new { status = 429, body = new { }, retry = 17 };
            if (route == "api/account/login")
            {
                Expect(body.GetProperty("payload").GetProperty("email").GetString() == email);
                return new { status = 200, body = new CatalogLogin(token, new(Guid.NewGuid(), email, "Автор", null, false)) };
            }
            Expect(body.GetProperty("session_id").GetString() == token);
            if (route == $"api/solutions/{publicId}/comments")
            {
                Expect(body.GetProperty("payload").GetProperty("parentId").GetInt64() == 5);
                return new { status = 200, body = new SolutionDiscussion(rules,0,1,1,
                    [new SolutionComment(7,Guid.NewGuid(),"Автор",true,"Ответ",DateTimeOffset.UtcNow,5,"Читатель","Вопрос")],false) };
            }
            if (route == $"api/solutions/{publicId}/vote")
            {
                Expect(body.GetProperty("payload").GetProperty("choice").GetInt32() == -1);
                Expect(body.GetProperty("payload").GetProperty("rulesId").GetGuid() == rules);
                return new { status = 200, body = new SolutionDiscussion(rules,-1,0,1,[],false) };
            }
            return route == "api/account/logout" ? new { status = 204, body = (object?)null } :
                new { status = 200, body = Array.Empty<CatalogOwnPublication>() };
        }));
        var api = new CommunityCatalogClient(http);
        try { await api.RequestCodeAsync(email, false); throw new Exception("Повторная регистрация."); }
        catch (EmailAlreadyRegisteredException) { }
        try { await api.RequestCodeAsync(email, true); throw new Exception("Не получен ответ о лимите."); }
        catch (CodeRetryException error) { Expect(error.Delay == TimeSpan.FromSeconds(17)); }
        await api.LoginAsync(new(email, "test-password"));
        Expect(api.CanSubmit && api.CanPublishDirectly && (await api.LoadMyPublicationsAsync()).Count == 0);
        Expect((await api.CommentAsync(publicId,"Ответ",5))?.Posts.Single() is { IsAuthor:true, ParentId:5 });
        Expect(await api.VoteAsync(publicId,rules,-1) is { MyVote:-1, Dislikes:1 });
        await api.LogOutAsync();
        Expect(!api.CanSubmit && api.Account is null);
    }
}
