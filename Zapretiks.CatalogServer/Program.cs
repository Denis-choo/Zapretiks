using System.Text.Json;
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
var keys = new CatalogKeys(config);
var directory = config["DataDirectory"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zapretiks", "CatalogServer");
using var store = new CatalogStore(Path.GetFullPath(directory));
var app = builder.Build();

app.MapGet("/api/solutions", () => Results.Json(store.Published(), CatalogStore.Json));
var privateApi = app.MapGroup("/api");
privateApi.AddEndpointFilter((context, next) =>
{
    context.HttpContext.Response.Headers.CacheControl = "no-store";
    return next(context);
});
privateApi.MapGet("/submissions", (HttpRequest request) => keys.Author(request) is { } author
    ? Results.Json(store.ForAuthor(author), CatalogStore.Json)
    : Results.Unauthorized());
privateApi.MapPost("/submissions", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    var author = keys.Author(request);
    if (author is null) return Results.Unauthorized();
    if (!request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    try
    {
        var solution = await JsonSerializer.DeserializeAsync<SolutionProfile>(request.Body, CatalogStore.Json, cancellationToken);
        if (solution is null) return Error(400, "В заявке отсутствует решение.");
        var (receipt, created) = store.Submit(solution, author);
        return Results.Json(receipt, CatalogStore.Json, statusCode: created ? 201 : 200);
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

privateApi.MapGet("/moderation/submissions", (HttpRequest request) => keys.CanModerate(request)
    ? Results.Json(store.Pending(), CatalogStore.Json)
    : Results.Unauthorized());
privateApi.MapPost("/moderation/submissions/{id:guid}/approve", (HttpRequest request, Guid id) => Review(request, id, true));
privateApi.MapPost("/moderation/submissions/{id:guid}/reject", (HttpRequest request, Guid id) => Review(request, id, false));

async Task<IResult> Review(HttpRequest request, Guid id, bool approve)
{
    if (!keys.CanModerate(request)) return Results.Unauthorized();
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
