using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed class CodeRetryException(TimeSpan delay) : InvalidOperationException("Письмо уже запрошено.")
{
    public TimeSpan Delay { get; } = delay;
}

public sealed partial class CommunityCatalogClient
{
    private CatalogLogin? login;
    public CatalogAccount? Account => login?.Account;

    public Task RequestCodeAsync(string email, bool reset, CancellationToken token = default) =>
        SendAccountAsync<object>(HttpMethod.Post, reset ? "api/account/reset-code" : "api/account/registration-code",
            new AccountEmail(email), authenticate: false, token);

    public async Task LoginAsync(AccountCredentials input, CancellationToken token = default) =>
        login = await ReadLoginAsync("api/account/login", input, token).ConfigureAwait(false);

    public async Task RegisterAsync(AccountRegistration input, CancellationToken token = default) =>
        login = await ReadLoginAsync("api/account/register", input, token).ConfigureAwait(false);

    public Task ResetPasswordAsync(AccountPasswordReset input, CancellationToken token = default) =>
        SendAccountAsync<object>(HttpMethod.Post, "api/account/reset-password", input, authenticate: false, token);

    public async Task LogOutAsync(CancellationToken token = default)
    {
        try { await SendAccountAsync<object>(HttpMethod.Post, "api/account/logout", null, authenticate: true, token).ConfigureAwait(false); }
        finally { login = null; }
    }

    public async Task UpdateProfileAsync(AccountProfileChange input, CancellationToken token = default)
    {
        var session = login ?? throw new InvalidOperationException("Войдите в аккаунт.");
        var result = await SendAccountAsync<CatalogAccount>(HttpMethod.Put, "api/account/me", input, authenticate: true, token)
            .ConfigureAwait(false);
        if (result?.Id != session.Account.Id)
            throw new InvalidDataException("Сервер вернул другой аккаунт.");
        login = session with { Account = result };
    }

    public async Task<IReadOnlyList<CatalogPublicationInfo>> LoadMetadataAsync(CancellationToken token = default) =>
        await SendAccountAsync<CatalogPublicationInfo[]>(HttpMethod.Get, "api/catalog/metadata", null, authenticate: false, token)
            .ConfigureAwait(false) ?? [];

    public Task<CatalogAuthor?> LoadAuthorAsync(Guid id, CancellationToken token = default) =>
        SendAccountAsync<CatalogAuthor>(HttpMethod.Get, $"api/people/{id:D}", null, authenticate: false, token);

    public async Task<IReadOnlyList<CatalogOwnPublication>> LoadMyPublicationsAsync(CancellationToken token = default) =>
        await SendAccountAsync<CatalogOwnPublication[]>(HttpMethod.Get, "api/account/solutions", null, authenticate: true, token)
            .ConfigureAwait(false) ?? [];

    public async Task<IReadOnlyList<CatalogReviewItem>> LoadReviewQueueAsync(CancellationToken token = default) =>
        await SendAccountAsync<CatalogReviewItem[]>(HttpMethod.Get, "api/moderation/queue", null, authenticate: true, token)
            .ConfigureAwait(false) ?? [];

    public Task ReviewAsync(Guid id, bool approve, string? reason, CancellationToken token = default) =>
        SendAccountAsync<object>(HttpMethod.Post, $"api/moderation/submissions/{id:D}/{(approve ? "approve" : "reject")}",
            !approve && !string.IsNullOrWhiteSpace(reason) ? new { reason } : null, authenticate: true, token);

    public Task RateAsync(string id, int value, CancellationToken token = default) =>
        SendAccountAsync<object>(HttpMethod.Put, $"api/solutions/{Uri.EscapeDataString(id)}/rating", new CatalogRating(value),
            authenticate: true, token);

    public Task RemovePublicationAsync(string id, CancellationToken token = default) =>
        SendAccountAsync<object>(HttpMethod.Delete, $"api/moderation/solutions/{Uri.EscapeDataString(id)}", null, authenticate: true, token);

    private async Task<CatalogLogin> ReadLoginAsync(string path, object input, CancellationToken token)
    {
        var response = await SendAccountAsync<CatalogLogin>(HttpMethod.Post, path, input, authenticate: false, token).ConfigureAwait(false);
        if (response is null || !CommunityPublication.IsValidKey(response.Token) || response.Account is null || response.Account.Id == Guid.Empty)
            throw new InvalidDataException("Сервер не подтвердил вход.");
        return response;
    }

    private async Task<T?> SendAccountAsync<T>(HttpMethod method, string path, object? body, bool authenticate, CancellationToken token)
        where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: ProfileJson.Options);
            await request.Content.LoadIntoBufferAsync(token).ConfigureAwait(false);
        }
        var session = login;
        if (authenticate)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session?.Token ?? authorToken ??
                throw new InvalidOperationException("Войдите в аккаунт."));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(22));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Accepted)
            return null;
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound && method == HttpMethod.Get)
                return null;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                if (path is "api/account/registration-code" or "api/account/reset-code" &&
                    response.Headers.RetryAfter?.Delta is { } delay && delay.TotalSeconds is > 0 and <= 60)
                    throw new CodeRetryException(delay);
                throw new InvalidOperationException("Слишком много попыток. Повторите через минуту.");
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && authenticate)
            {
                if (path is "api/account/me" or "api/account/solutions")
                {
                    Interlocked.CompareExchange(ref login, null, session);
                    throw new UnauthorizedAccessException("Сессия истекла. Войдите снова.");
                }
                throw new UnauthorizedAccessException("Недостаточно прав для этого действия.");
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && path == "api/account/login")
                throw new InvalidOperationException("Неверная почта или пароль.");
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                await response.Content.LoadIntoBufferAsync(8192, deadline.Token).ConfigureAwait(false);
                try
                {
                    var problem = await response.Content.ReadFromJsonAsync<AccountError>(ProfileJson.Options, deadline.Token).ConfigureAwait(false);
                    if (problem?.Error is { Length: > 0 and <= 500 } message)
                        throw new InvalidOperationException(message);
                }
                catch (JsonException) { /* A gateway can return an unrelated error document. */ }
            }
            throw new InvalidOperationException("Не удалось выполнить запрос. Попробуйте позже.");
        }
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("Не удалось получить ответ от каталога.");
        await response.Content.LoadIntoBufferAsync(24 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        return await ProfileJson.ReadAsync<T>(stream, deadline.Token).ConfigureAwait(false);
    }

    private sealed record AccountError(string Error);
}
