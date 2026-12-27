using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Zapretiks.Infrastructure;

/// <summary>Translates the existing desktop catalog contract to the single, restricted PostgREST endpoint.</summary>
public static class TatNetCatalog
{
    // Public application identifier. All permissions and identity checks are enforced in the database.
    public const string Url = "https://1bf7ed6733a6b899862d764f42333999.supa.tatnet.cloud/";
    private const string PublishableKey = "sb_publishable_sPJbHEKgL0JVxQOkPcqC42iaafDw";

    public static HttpClient CreateClient() => CreateClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate
    });

    internal static HttpClient CreateClient(HttpMessageHandler transport) =>
        new(new Gateway(transport)) { BaseAddress = new Uri(Url) };

    private sealed class Gateway(HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        private const int MaximumResponse = 32 * 1024 * 1024;
        private static readonly Uri Endpoint = new(new Uri(Url), "rest/v1/rpc/zapretiks_api");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } target ||
                !target.AbsoluteUri.StartsWith(Url + "api/", StringComparison.Ordinal) ||
                target.Query.Length != 0 || target.Fragment.Length != 0)
                throw new InvalidOperationException("Некорректный адрес каталога.");

            var payload = request.Content is null
                ? JsonSerializer.SerializeToElement(new { })
                : await request.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
            using var rpc = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new
                {
                    verb = request.Method.Method,
                    route = target.AbsolutePath[1..],
                    payload,
                    session_id = request.Headers.Authorization?.Parameter
                })
            };
            rpc.Headers.Add("apikey", PublishableKey);
            rpc.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            using var result = await base.SendAsync(rpc, token).ConfigureAwait(false);
            if (!result.IsSuccessStatusCode)
                throw new HttpRequestException("Каталог временно недоступен. Попробуйте позже.", null, result.StatusCode);

            await result.Content.LoadIntoBufferAsync(MaximumResponse, token).ConfigureAwait(false);
            using var document = await ParseResponseAsync(result, token).ConfigureAwait(false);
            var envelope = document.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("status", out var status) ||
                status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code is < 200 or > 599 ||
                !envelope.TryGetProperty("body", out var body))
                throw new InvalidDataException("Каталог вернул некорректный ответ.");

            var response = new HttpResponseMessage((HttpStatusCode)code) { RequestMessage = request };
            if (code != 204 && body.ValueKind != JsonValueKind.Null)
                response.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
            if (code == 429 && envelope.TryGetProperty("retry", out var retry) && retry.TryGetInt32(out var seconds))
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)));
            return response;
        }

        private static async Task<JsonDocument> ParseResponseAsync(HttpResponseMessage result, CancellationToken token)
        {
            try
            {
                return await JsonDocument.ParseAsync(
                    await result.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token)
                    .ConfigureAwait(false);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Каталог вернул некорректный ответ.", error);
            }
        }
    }
}
