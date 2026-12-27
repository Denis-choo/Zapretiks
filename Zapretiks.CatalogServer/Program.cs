using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Zapretiks.CatalogServer;
using Zapretiks.Core;

if (args.FirstOrDefault() is "backup" or "restore")
{
    Environment.ExitCode = CatalogMaintenance.Run(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration[WebHostDefaults.ServerUrlsKey]))
    builder.WebHost.UseUrls("http://127.0.0.1:5187");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 512 * 1024);

var config = builder.Configuration.GetSection("Catalog");
var accountConfig = config.GetSection("Accounts");
var useAccounts = !string.IsNullOrWhiteSpace(accountConfig["AdminEmail"]);
var keys = useAccounts ? null : new CatalogKeys(config);
var directory = Path.GetFullPath(config["DataDirectory"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zapretiks", "CatalogServer"));
using var store = new CatalogStore(directory, config.GetValue<bool>("ReviewKeySubmissions"));
var accounts = useAccounts ? new AccountStore(directory, accountConfig) : null;
builder.Services.AddRateLimiter(AccountEndpoints.ConfigureLimits);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    if (useAccounts && context.Request.Path.StartsWithSegments("/api") && !context.Request.IsHttps &&
        (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address)))
    {
        context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
        return;
    }
    await next();
});
app.UseRateLimiter();
var accountApi = accounts is null ? null : new AccountEndpoints(accounts, accountConfig.GetSection("Smtp"), app.Logger);

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/api/solutions", () => Results.Json(store.Published(), CatalogStore.Json));
app.MapGet("/api/catalog/metadata", () => Results.Json(store.Metadata(accounts), CatalogStore.Json));
app.MapGet("/api/people/{id:guid}", (Guid id) => accounts?.FindAuthor(id) is { } author
    ? Results.Json(author, CatalogStore.Json) : Results.NotFound());
var privateApi = app.MapGroup("/api");
privateApi.AddEndpointFilter((context, next) =>
{
    context.HttpContext.Response.Headers.CacheControl = "no-store";
    return next(context);
});
accountApi?.Map(privateApi);
privateApi.MapGet("/submissions", (HttpRequest request) =>
{
    var account = accountApi?.Resolve(request);
    var author = account?.Nickname ?? keys?.Author(request);
    return author is null ? Results.Unauthorized() : Results.Json(store.ForAuthor(author, account?.Id), CatalogStore.Json);
});
privateApi.MapPost("/submissions", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var account = accountApi?.Resolve(request);
    var author = account?.Nickname ?? keys?.Author(request);
    if (author is null) return Results.Unauthorized();
    if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    try
    {
        var solution = await JsonSerializer.DeserializeAsync<SolutionProfile>(request.Body, CatalogStore.Json, cancellationToken);
        if (solution is null) return Error(400, "В заявке отсутствует решение.");
        var (receipt, created) = store.Submit(solution, author, account?.Id);
        return Results.Json(receipt, CatalogStore.Json, statusCode: created ? 201 : 200);
    }
    catch (PublicationLimitException)
    {
        return Error(429, "Слишком много публикаций. Повторите через минуту.");
    }
    catch (JsonException)
    {
        return Error(400, "Проверьте формат JSON и поля решения.");
    }
    catch (InvalidDataException error)
    {
        return Error(400, error.Message);
    }
    catch (CatalogCapacityException error)
    {
        return Error(409, error.Message);
    }
});

privateApi.MapGet("/moderation/submissions", (HttpRequest request) => CanModerate(request)
    ? Results.Json(store.Pending(), CatalogStore.Json)
    : Results.Unauthorized());
privateApi.MapPost("/moderation/submissions/{id:guid}/approve", (HttpRequest request, Guid id) => Review(request, id, true));
privateApi.MapPost("/moderation/submissions/{id:guid}/reject", (HttpRequest request, Guid id) => Review(request, id, false));
privateApi.MapGet("/moderation/queue", (HttpRequest request) => CanModerate(request)
    ? Results.Json(store.Pending().Select(item => new CatalogReviewItem(item.Id, item.Solution)), CatalogStore.Json)
    : Results.Unauthorized());
privateApi.MapGet("/account/solutions", (HttpRequest request) => accountApi?.Resolve(request) is { } account
    ? Results.Json(store.ForAccount(account.Id), CatalogStore.Json) : Results.Unauthorized());
privateApi.MapDelete("/moderation/solutions/{id}", (HttpRequest request, string id) => CanModerate(request)
    ? AccountEndpoints.Validate(() => store.RemovePublication(id) ? Results.NoContent() : Results.NotFound())
    : Results.Unauthorized());
privateApi.MapPut("/solutions/{id}/rating", (HttpRequest request, string id, CatalogRating rating) =>
    accountApi?.Resolve(request) is { } account
        ? AccountEndpoints.Validate(() => store.Rate(id, account.Id, rating.Value) ? Results.NoContent() : Results.NotFound())
        : Results.Unauthorized());

bool CanModerate(HttpRequest request) => accountApi?.IsAdmin(request) == true || keys?.CanModerate(request) == true;

async Task<IResult> Review(HttpRequest request, Guid id, bool approve)
{
    if (!CanModerate(request)) return Results.Unauthorized();
    try
    {
        string? reason = null;
        if (!approve)
        {
            // Existing moderators send an empty POST. A chunked request can also have an empty body.
            var token = request.HttpContext.RequestAborted;
            var reader = request.BodyReader;
            var first = await reader.ReadAtLeastAsync(1, token);
            var hasBody = !first.Buffer.IsEmpty;
            reader.AdvanceTo(first.Buffer.Start);
            if (hasBody)
            {
                if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                var feedback = await JsonSerializer.DeserializeAsync<RejectionRequest>(reader, CatalogStore.Json, token);
                reason = Submission.NormalizeRejectionReason(feedback?.Reason);
            }
        }
        return store.Review(id, approve, reason) switch
        {
            ReviewResult.Missing => Results.NotFound(),
            ReviewResult.Conflict => Error(409, "По этой версии заявки уже принято другое решение."),
            _ => Results.NoContent()
        };
    }
    catch (JsonException)
    {
        return Error(400, "Передайте причину отказа в строковом поле reason.");
    }
    catch (InvalidDataException error)
    {
        return Error(400, error.Message);
    }
    catch (CatalogCapacityException error)
    {
        return Error(409, error.Message);
    }
}

static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);
app.Run();
