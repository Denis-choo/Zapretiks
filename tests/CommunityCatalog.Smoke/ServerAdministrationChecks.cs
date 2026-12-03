using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    // Extra fields could leak another author's data, unpublished addresses or an entire cover.
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record AuthorRow(string LocalId, string Id, string Name, string Status,
        [property: JsonRequired] string? RejectionReason);

    private static async Task<AuthorRow[]> AuthorRowsAsync(HttpClient http)
    {
        using var response = await http.GetAsync("api/submissions");
        response.EnsureSuccessStatusCode();
        Check(response.Headers.CacheControl?.NoStore == true, "У приватного списка нет Cache-Control: no-store.");
        return await response.Content.ReadFromJsonAsync<AuthorRow[]>()
            ?? throw new InvalidDataException("Ожидался список заявок автора.");
    }

    private static async Task CheckServerAdministrationAsync(TestServer server, string temp, SolutionProfile approved)
    {
        using var first = Http(server.Address);
        using var second = Http(server.Address);
        using var moderator = Http(server.Address);
        using var anonymous = Http(server.Address);
        first.DefaultRequestHeaders.Authorization = new("Bearer", server.AuthorKey);
        second.DefaultRequestHeaders.Authorization = new("Bearer", server.SecondAuthorKey);
        moderator.DefaultRequestHeaders.Authorization = new("Bearer", server.ModeratorKey);
        using var publicAccess = await anonymous.GetAsync("api/submissions");
        using var moderatorAccess = await moderator.GetAsync("api/submissions");
        Check(Denied(publicAccess) && Denied(moderatorAccess), "Чужая роль получила список автора.");

        var firstApproved = (await AuthorRowsAsync(first)).Single();
        Check(firstApproved.Status == "approved" && firstApproved.LocalId == approved.Id &&
            firstApproved.Name == approved.Name && firstApproved.RejectionReason is null, "Потеряна связь заявки с локальным решением.");
        var secondApi = new CommunityCatalogClient(second, server.SecondAuthorKey);
        var other = approved with { Name = "Решение второго автора" };
        await secondApi.SubmitAsync(other);
        var secondPending = (await AuthorRowsAsync(second)).Single();
        Check(secondPending.LocalId == approved.Id && secondPending.Id != firstApproved.Id && secondPending.Name == other.Name &&
            secondPending.Status == "pending" && (await AuthorRowsAsync(first)).Single() == firstApproved,
            "Заявки разных авторов с одинаковым локальным ID смешались.");
        var reject = $"{QueuePath}/{secondPending.Id}/reject";
        foreach (var invalid in new[] { new string('я', 501), "Два\u0001слова" })
        {
            using var response = await moderator.PostAsJsonAsync(reject, new { reason = invalid });
            Check(response.StatusCode == HttpStatusCode.BadRequest, "Некорректная причина принята.");
        }
        Check((await AuthorRowsAsync(second)).Single() == secondPending, "Некорректный отказ изменил заявку.");
        const string reason = "Уточните адрес игрового сервера.";
        using var rejection = await moderator.PostAsJsonAsync(reject, new { reason = $"  {reason} " });
        rejection.EnsureSuccessStatusCode();
        using var duplicate = await moderator.PostAsJsonAsync(reject, new { reason = "Другая причина" });
        duplicate.EnsureSuccessStatusCode();
        var secondRejected = secondPending with { Status = "rejected", RejectionReason = reason };
        Check((await AuthorRowsAsync(second)).Single() == secondRejected && (await AuthorRowsAsync(first)).Single() == firstApproved,
            "Причина отказа должна быть неизменной и доступной только владельцу.");
        Console.WriteLine("PASS Приватные статусы двух авторов изолированы. Повторный отказ сохраняет первую причину.");

        var firstApi = new CommunityCatalogClient(first, server.AuthorKey);
        var pending = approved with { Id = "local-awaiting-review", Name = "Ещё на проверке" };
        await firstApi.SubmitAsync(pending);
        var queueId = (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single().Id;
        var catalogPath = Path.Combine(server.DataDirectory, "catalog.json");
        var backup = Path.Combine(temp, "резервная копия.json");
        await server.CheckCommandAsync("backup", backup, shouldSucceed: true);
        var backupText = await File.ReadAllTextAsync(backup);
        Check(!new[] { server.AuthorKey, server.SecondAuthorKey, server.ModeratorKey }.Any(backupText.Contains), "В копии есть ключ доступа.");
        await secondApi.SubmitAsync(other with { Description = "Адрес уточнён" });
        var revised = (await AuthorRowsAsync(second)).Single();
        Check(revised.Status == "pending" && revised.Id != secondRejected.Id && revised.RejectionReason is null,
            "Новая редакция должна начинать отдельную проверку.");
        await server.CheckCommandAsync("backup", backup, shouldSucceed: false);
        await server.CheckCommandAsync("restore", backup, shouldSucceed: false);
        Check((await AuthorRowsAsync(second)).Single() == revised && await File.ReadAllTextAsync(backup) == backupText,
            "Заблокированная операция изменила каталог или исходную копию.");
        server.Dispose();
        var beforeRestore = await File.ReadAllBytesAsync(catalogPath);
        var malformed = JsonNode.Parse(backupText)!.AsArray();
        malformed.Add(malformed[0]!.DeepClone());
        var invalidBackup = Path.Combine(temp, "duplicate.json");
        await File.WriteAllTextAsync(invalidBackup, malformed.ToJsonString());
        await server.CheckCommandAsync("restore", invalidBackup, shouldSucceed: false);
        var afterFailure = await File.ReadAllBytesAsync(catalogPath);
        Check(beforeRestore.SequenceEqual(afterFailure), "Повреждённая копия заменила рабочий каталог.");
        await server.CheckCommandAsync("restore", backup, shouldSucceed: true);
        var rescue = Directory.GetFiles(server.DataDirectory, "catalog.before-restore-*.json").Single();
        var rescued = await File.ReadAllBytesAsync(rescue);
        Check(beforeRestore.SequenceEqual(rescued) && await File.ReadAllTextAsync(backup) == backupText,
            "Восстановление не сохранило предыдущие данные или изменило исходную резервную копию.");
        await server.StartAsync();
        Check((await AuthorRowsAsync(second)).Single() == secondRejected &&
            (await moderator.GetFromJsonAsync<PendingItem[]>(QueuePath))!.Single().Id == queueId &&
            (await new CommunityCatalogClient(anonymous).LoadPublishedAsync()).Single().Name == approved.Name,
            "После восстановления потеряна публикация, очередь или причина отказа.");
        Console.WriteLine("PASS Копия снята на работающем сервере. Восстановление возвращает очередь, публикацию и причину отказа.");

        var legacy = JsonNode.Parse(backupText)!.AsArray();
        foreach (var entry in legacy)
            entry!["latest"]!.AsObject().Remove("rejectionReason");
        var legacyBackup = Path.Combine(temp, "legacy.json");
        await File.WriteAllTextAsync(legacyBackup, legacy.ToJsonString());
        server.Dispose();
        await server.CheckCommandAsync("restore", legacyBackup, shouldSucceed: true);
        await server.StartAsync();
        Check((await AuthorRowsAsync(second)).Single() == (secondRejected with { RejectionReason = null }),
            "Отказ без причины из предыдущей версии каталога не восстановлен.");
        Console.WriteLine("PASS Старая копия каталога открывается. Ошибка в данных копии сохраняет рабочий файл.");
    }
}
