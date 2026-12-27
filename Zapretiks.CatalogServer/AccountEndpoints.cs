using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Zapretiks.Core;

namespace Zapretiks.CatalogServer;

internal sealed class AccountEndpoints(AccountStore accounts, IConfigurationSection smtp, ILogger logger)
{
    private bool MailConfigured => !string.IsNullOrWhiteSpace(smtp["Host"]) &&
        MailAddress.TryCreate(smtp["From"], out _) &&
        (string.IsNullOrWhiteSpace(smtp["Username"]) || !string.IsNullOrWhiteSpace(smtp["Password"]));

    public static void ConfigureLimits(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy("account", context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new()
            {
                PermitLimit = 25,
                Window = TimeSpan.FromMinutes(1)
            }));
    }

    public void Map(RouteGroupBuilder privateApi)
    {
        var routes = privateApi.MapGroup("/account").RequireRateLimiting("account");
        routes.MapPost("/registration-code", (AccountEmail input, HttpResponse response, CancellationToken token) =>
            SendCodeAsync(input, false, response, token));
        routes.MapPost("/reset-code", (AccountEmail input, HttpResponse response, CancellationToken token) =>
            SendCodeAsync(input, true, response, token));
        routes.MapPost("/register", (AccountRegistration input) => Validate(() => Results.Json(accounts.Register(input), CatalogStore.Json)));
        routes.MapPost("/reset-password", (AccountPasswordReset input) => Validate(() =>
        {
            accounts.ResetPassword(input);
            return Results.NoContent();
        }));
        routes.MapPost("/login", (AccountCredentials input) => Validate(() => accounts.Login(input) is { } login
            ? Results.Json(login, CatalogStore.Json) : Error(401, "Неверная почта или пароль.")));
        routes.MapPost("/logout", (HttpRequest request) =>
        {
            accounts.Logout(Bearer(request));
            return Results.NoContent();
        });
        routes.MapGet("/me", (HttpRequest request) => Resolve(request) is { } account
            ? Results.Json(accounts.Describe(account), CatalogStore.Json) : Results.Unauthorized());
        routes.MapPut("/me", (HttpRequest request, AccountProfileChange change) => Resolve(request) is { } account
            ? Validate(() => Results.Json(accounts.UpdateProfile(account.Id, change), CatalogStore.Json)) : Results.Unauthorized());
    }

    internal StoredAccount? Resolve(HttpRequest request) => accounts.Authenticate(Bearer(request));
    internal bool IsAdmin(HttpRequest request) => Resolve(request) is { } account && accounts.IsAdmin(account);

    private async Task<IResult> SendCodeAsync(AccountEmail input, bool reset, HttpResponse response, CancellationToken token)
    {
        CodeDelivery challenge;
        try { challenge = accounts.IssueCode(input.Email, reset); }
        catch (EmailAlreadyRegisteredException error) { return Error(409, error.Message); }
        catch (CodeCooldownException cooldown)
        {
            response.Headers.RetryAfter = cooldown.Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Error(429, "Письмо уже запрошено.");
        }
        catch (InvalidDataException error) { return Error(400, error.Message); }

        if (!MailConfigured)
        {
            accounts.CancelCode(challenge.Email, reset, challenge.Code);
            return Error(503, "Отправка писем ещё не настроена владельцем каталога.");
        }
        try
        {
            using var message = new MailMessage(new MailAddress(smtp["From"]!, "Zapretiks"), new MailAddress(challenge.Email))
            {
                Subject = reset ? "Восстановление пароля Zapretiks" : "Регистрация в Zapretiks",
                Body = MessageBody(challenge)
            };
            using var mail = new SmtpClient(smtp["Host"]!, smtp.GetValue("Port", 587)) { EnableSsl = true };
            if (smtp["Username"] is { Length: > 0 } user)
                mail.Credentials = new NetworkCredential(user, smtp["Password"]);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await mail.SendMailAsync(message, deadline.Token);
        }
        catch (Exception error) when (error is SmtpException or IOException or InvalidOperationException or OperationCanceledException)
        {
            accounts.CancelCode(challenge.Email, reset, challenge.Code);
            logger.LogWarning("Catalog email delivery failed ({FailureKind}).", error.GetType().Name);
            return Error(503, "Почтовый сервер сейчас недоступен. Попробуйте позже.");
        }
        return Results.Accepted();
    }

    internal static string MessageBody(CodeDelivery delivery) => delivery.MatchesPurpose
        ? $"Ваш код: {delivery.Code}\n\nКод действует 10 минут. Никому его не сообщайте."
        : "Аккаунта с этим адресом нет. Откройте «Создать аккаунт» и запросите код регистрации.";

    private static string? Bearer(HttpRequest request) =>
        AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var parsed) &&
        string.Equals(parsed.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) && CommunityPublication.IsValidKey(parsed.Parameter)
            ? parsed.Parameter : null;

    internal static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    internal static IResult Validate(Func<IResult> action)
    {
        try { return action(); }
        catch (InvalidDataException error) { return Error(400, error.Message); }
        catch (EmailAlreadyRegisteredException error) { return Error(409, error.Message); }
        catch (CatalogCapacityException error) { return Error(409, error.Message); }
    }
}
