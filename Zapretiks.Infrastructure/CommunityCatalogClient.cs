using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed partial class CommunityCatalogClient : ICommunityCatalog
{
    private const int MaxCatalogBytes = 8 * 1024 * 1024;
    private readonly HttpClient client;
    private readonly string? authorToken;

    public CommunityCatalogClient(HttpClient client, string? authorToken = null)
    {
        if (!IsSupportedEndpoint(client.BaseAddress))
            throw new ArgumentException("Укажите HTTPS-адрес каталога или локальный HTTP-адрес.", nameof(client));
        this.client = client;
        this.authorToken = string.IsNullOrWhiteSpace(authorToken) ? null : authorToken;
    }

    public bool CanSubmit => CurrentToken is not null;
    public bool CanPublishDirectly => CanSubmit;
    private string? CurrentToken => login?.Token ?? authorToken;

    public static bool IsSupportedEndpoint(Uri? uri) => uri is { IsAbsoluteUri: true }
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsolutePath.EndsWith('/')
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host == "localhost" || IPAddress.TryParse(uri.IdnHost, out var address) && IPAddress.IsLoopback(address)));

    public async Task<IReadOnlyList<SolutionProfile>> LoadPublishedAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/solutions");
        var solutions = await ReadResponseAsync<SolutionProfile[]>(request, MaxCatalogBytes, cancellationToken).ConfigureAwait(false);
        return ValidatePublications(solutions);
    }

    private static SolutionProfile[] ValidatePublications(SolutionProfile[] solutions)
    {
        if (solutions is null || solutions.Length > 256)
            throw new InvalidDataException("Сервер вернул слишком много решений.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return solutions.Select(solution =>
        {
            var publication = ProfileJson.NormalizeUnique(solution, ids);
            if (!publication.Id.StartsWith("community-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(publication.Id["community-".Length..], "N", out _) ||
                publication.Source != CommunityPublication.Source || publication.IsDemo || publication.IsVerified ||
                publication.ReportUrl is not null || !CommunityPublication.HasAddresses(publication))
                throw new InvalidDataException("Сервер вернул некорректную публикацию.");
            return publication;
        }).ToArray();
    }

    public async Task<SubmissionStatus> SubmitAsync(SolutionProfile solution, CancellationToken cancellationToken = default)
    {
        var normalized = ProfileValidation.Normalize(solution);
        if (normalized.IsDemo || normalized.IsVerified || normalized.ReportUrl is not null ||
            !CommunityPublication.HasAddresses(normalized))
            throw new InvalidDataException("Для публикации нужно своё решение с адресами.");
        using var request = AuthorRequest(HttpMethod.Post);
        request.Content = JsonContent.Create(normalized, options: ProfileJson.Options);
        var receipt = await ReadResponseAsync<SubmissionReceipt>(request, 4096, cancellationToken).ConfigureAwait(false);
        if (receipt.Id == Guid.Empty)
            throw new InvalidDataException("Сервер не вернул номер заявки.");
        return ParseStatus(receipt.Status);
    }

    public async Task<IReadOnlyList<AuthorSubmission>> LoadMySubmissionsAsync(CancellationToken cancellationToken = default)
    {
        using var request = AuthorRequest(HttpMethod.Get);
        var submissions = await ReadResponseAsync<SubmissionRow[]>(request, 1024 * 1024, cancellationToken).ConfigureAwait(false);
        if (submissions.Length > 256)
            throw new InvalidDataException("Сервер вернул слишком много заявок.");

        var localIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return submissions.Select(row =>
        {
            if (row is null || row.Id == Guid.Empty || row.LocalId is not { Length: >= 1 and <= 80 } ||
                !localIds.Add(row.LocalId))
                throw new InvalidDataException("Сервер вернул некорректный список заявок.");
            var status = ParseStatus(row.Status);
            if (row.RejectionReason is { } reason &&
                (status != SubmissionStatus.Rejected || reason.Length > 500 || reason.Any(char.IsControl)))
                throw new InvalidDataException("Сервер вернул некорректное пояснение к заявке.");
            return new AuthorSubmission(row.LocalId, status, row.RejectionReason);
        }).ToArray();
    }

    private HttpRequestMessage AuthorRequest(HttpMethod method)
    {
        if (!CanSubmit)
            throw new InvalidOperationException("Войдите в аккаунт, чтобы работать с публикациями.");
        var request = new HttpRequestMessage(method, "api/submissions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CurrentToken);
        return request;
    }

    private static SubmissionStatus ParseStatus(string? value) => value switch
    {
        "pending" => SubmissionStatus.Pending,
        "approved" => SubmissionStatus.Approved,
        "rejected" => SubmissionStatus.Rejected,
        _ => throw new InvalidDataException("Сервер не подтвердил статус заявки.")
    };

    private async Task<T> ReadResponseAsync<T>(HttpRequestMessage request, int limit, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (request.Headers.Authorization is { } auth &&
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized && UsesTatNet)
                ForgetLogin(auth.Parameter, expired: true);
            throw new UnauthorizedAccessException(response.StatusCode == HttpStatusCode.Forbidden
                ? "Нет прав на это действие." : "Доступ к публикациям истёк. Войдите в аккаунт снова.");
        }
        if (request.Method == HttpMethod.Post && !response.IsSuccessStatusCode)
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.BadRequest:
                    throw new InvalidDataException("Сервер отклонил содержимое решения. Проверьте поля и адреса.");
                case HttpStatusCode.TooManyRequests:
                    throw new InvalidOperationException("Слишком много публикаций. Повторите через минуту.");
                case HttpStatusCode.RequestEntityTooLarge:
                    throw new InvalidDataException("Решение слишком большое для отправки. Сократите списки или уменьшите обложку.");
                case HttpStatusCode.Conflict:
                    throw new InvalidOperationException("В каталоге достигнут лимит места. Обратитесь к владельцу каталога.");
            }
        }
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(limit, deadline.Token).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        return await ProfileJson.ReadAsync<T>(body, deadline.Token).ConfigureAwait(false);
    }

    private sealed record SubmissionReceipt(Guid Id, string Status);
    private sealed record SubmissionRow(string LocalId, Guid Id, string Name, string Status, string? RejectionReason);
}
