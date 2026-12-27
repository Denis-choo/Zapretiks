using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Zapretiks.Core;

namespace Zapretiks.CatalogServer;

internal sealed record StoredAccount(Guid Id, string Email, string Nickname, string PasswordHash, string? Avatar = null);
internal sealed record CodeDelivery(string Email, string Code, bool MatchesPurpose);
internal sealed class CodeCooldownException(int seconds) : Exception
{
    public int Seconds { get; } = seconds;
}

internal sealed class AccountStore
{
    private const int AccountLimit = 2000;
    private const int AvatarLimit = 96 * 1024;
    private static readonly TimeSpan SessionDuration = TimeSpan.FromDays(180);
    private readonly object gate = new();
    private readonly string path;
    private readonly PasswordHasher<StoredAccount> hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));
    private readonly StoredAccount dummyAccount;
    private readonly byte[] codeKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<(string Email, bool Reset), EmailChallenge> challenges = new();
    private readonly Dictionary<string, SessionTicket> sessions = new(StringComparer.Ordinal);
    private StoredAccount[] accounts;
    public string AdminEmail { get; }

    public AccountStore(string directory, IConfigurationSection config)
    {
        AdminEmail = NormalizeEmail(config["AdminEmail"]);
        dummyAccount = NewAccount(AdminEmail, "", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        path = Path.Combine(directory, "accounts.json");
        accounts = File.Exists(path) ? ReadAccounts(path) : [];
        if (config["AdminPassword"] is { Length: > 0 } initialPassword && !accounts.Any(IsAdmin))
        {
            ValidatePassword(initialPassword);
            var admin = NewAccount(AdminEmail, NormalizeNickname(config["AdminNickname"] ?? "Денис"), initialPassword);
            CheckAvailable(admin);
            Save([.. accounts, admin]);
        }
    }

    public bool IsAdmin(StoredAccount account) => account.Email == AdminEmail;

    public CatalogAccount Describe(StoredAccount account) =>
        new(account.Id, account.Email, account.Nickname, account.Avatar, IsAdmin(account));

    public CatalogAuthor? FindAuthor(Guid id)
    {
        lock (gate)
            return accounts.FirstOrDefault(candidate => candidate.Id == id) is { } account
                ? new(account.Id, account.Nickname, account.Avatar, IsAdmin(account)) : null;
    }

    public StoredAccount? Authenticate(string? token)
    {
        if (!CommunityPublication.IsValidKey(token)) return null;
        lock (gate)
        {
            var key = DigestToken(token!);
            var now = DateTimeOffset.UtcNow;
            if (!sessions.TryGetValue(key, out var ticket) || ticket.Expires <= now) return null;
            var account = accounts.FirstOrDefault(candidate => candidate.Id == ticket.AccountId);
            if (account is not null && ticket.Expires < now + SessionDuration - TimeSpan.FromDays(1))
                sessions[key] = ticket with { Expires = now + SessionDuration };
            return account;
        }
    }

    public void Logout(string? token)
    {
        if (token is null) return;
        lock (gate) sessions.Remove(DigestToken(token));
    }

    public CatalogLogin? Login(AccountCredentials credentials)
    {
        var email = NormalizeEmail(credentials.Email);
        ValidatePassword(credentials.Password);
        StoredAccount? account;
        lock (gate) account = accounts.FirstOrDefault(candidate => candidate.Email == email);
        var candidate = account ?? dummyAccount;
        var verified = hasher.VerifyHashedPassword(candidate, candidate.PasswordHash, credentials.Password);
        if (account is null || verified == PasswordVerificationResult.Failed)
            return null;

        lock (gate)
            return accounts.Any(candidate => candidate.Id == account.Id && candidate.PasswordHash == account.PasswordHash)
                ? OpenSession(accounts.First(candidate => candidate.Id == account.Id)) : null;
    }

    public CodeDelivery IssueCode(string? input, bool reset)
    {
        var email = NormalizeEmail(input);
        lock (gate)
        {
            var registered = accounts.Any(account => account.Email == email);
            if (!reset && registered) throw new EmailAlreadyRegisteredException();

            var now = DateTimeOffset.UtcNow;
            foreach (var key in challenges.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
                challenges.Remove(key);
            if (challenges.TryGetValue((email, reset), out var prior) && prior.SentAt.AddMinutes(1) > now)
                throw new CodeCooldownException((int)Math.Ceiling((prior.SentAt.AddMinutes(1) - now).TotalSeconds));
            if (prior is null && challenges.Count >= AccountLimit)
                throw new InvalidDataException("Слишком много запросов. Попробуйте позже.");
            // A reset for an unknown address must never create a usable code.
            var matches = !reset || registered;
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            challenges[(email, reset)] = new(CodeDigest(email, reset, code), now, now.AddMinutes(10), matches ? 5 : 0);
            return new(email, code, matches);
        }
    }

    public void CancelCode(string email, bool reset, string code)
    {
        lock (gate)
            if (challenges.TryGetValue((email, reset), out var challenge) &&
                CryptographicOperations.FixedTimeEquals(challenge.Hash, CodeDigest(email, reset, code)))
                challenges.Remove((email, reset));
    }

    public CatalogLogin Register(AccountRegistration request)
    {
        var email = NormalizeEmail(request.Email);
        var nickname = NormalizeNickname(request.Nickname);
        ValidatePassword(request.Password);
        lock (gate)
        {
            if (accounts.Any(candidate => candidate.Email == email))
                throw new EmailAlreadyRegisteredException();
            VerifyCode(email, false, request.Code);
            var account = NewAccount(email, nickname, request.Password);
            CheckAvailable(account);
            Save([.. accounts, account]);
            challenges.Remove((email, false));
            challenges.Remove((email, true));
            return OpenSession(account);
        }
    }

    public void ResetPassword(AccountPasswordReset request)
    {
        var email = NormalizeEmail(request.Email);
        ValidatePassword(request.Password);
        lock (gate)
        {
            VerifyCode(email, true, request.Code);
            var index = Array.FindIndex(accounts, candidate => candidate.Email == email);
            if (index < 0) throw new InvalidDataException("Запросите новый код.");
            var account = accounts[index];
            Replace(index, account with { PasswordHash = hasher.HashPassword(account, request.Password) });
            challenges.Remove((email, true));
            foreach (var token in sessions.Where(item => item.Value.AccountId == account.Id).Select(item => item.Key).ToArray())
                sessions.Remove(token);
        }
    }

    public CatalogAccount UpdateProfile(Guid id, AccountProfileChange change)
    {
        var nickname = NormalizeNickname(change.Nickname);
        var avatar = CoverImageData.Validate(change.Avatar);
        if (avatar is { Length: > AvatarLimit })
            throw new InvalidDataException("Аватар слишком большой. Выберите изображение меньшего размера.");
        lock (gate)
        {
            var index = Array.FindIndex(accounts, candidate => candidate.Id == id);
            var updated = accounts[index] with { Nickname = nickname, Avatar = avatar };
            if (accounts.Any(candidate => candidate.Id != id && string.Equals(candidate.Nickname, nickname, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Этот ник уже занят.");
            Replace(index, updated);
            return Describe(updated);
        }
    }

    private StoredAccount NewAccount(string email, string nickname, string password)
    {
        var account = new StoredAccount(Guid.NewGuid(), email, nickname, "");
        return account with { PasswordHash = hasher.HashPassword(account, password) };
    }

    private void CheckAvailable(StoredAccount account)
    {
        if (accounts.Length >= AccountLimit) throw new InvalidDataException("Регистрация временно недоступна.");
        if (accounts.Any(candidate => string.Equals(candidate.Nickname, account.Nickname, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Этот ник уже занят.");
    }

    private CatalogLogin OpenSession(StoredAccount account)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in sessions.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
            sessions.Remove(key);
        // Bound each account's active devices without keeping passwords in the client.
        foreach (var key in sessions.Where(item => item.Value.AccountId == account.Id)
            .OrderByDescending(item => item.Value.Expires).Skip(7).Select(item => item.Key).ToArray())
            sessions.Remove(key);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        sessions.Add(DigestToken(token), new(account.Id, now + SessionDuration));
        return new(token, Describe(account));
    }

    private void VerifyCode(string email, bool reset, string? code)
    {
        if (!challenges.TryGetValue((email, reset), out var challenge) || challenge.Attempts == 0 ||
            challenge.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Срок действия кода истёк. Запросите новый.");
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit) ||
            !CryptographicOperations.FixedTimeEquals(challenge.Hash, CodeDigest(email, reset, code)))
        {
            challenges[(email, reset)] = challenge with { Attempts = challenge.Attempts - 1 };
            throw new InvalidDataException("Проверьте шестизначный код из письма.");
        }
    }

    private byte[] CodeDigest(string email, bool reset, string code) =>
        HMACSHA256.HashData(codeKey, Encoding.UTF8.GetBytes($"{reset}\n{email}\n{code}"));

    private static string DigestToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static string NormalizeEmail(string? input)
    {
        var value = input?.Trim();
        if (value is not { Length: >= 5 and <= 254 } || value.Any(char.IsControl) ||
            !MailAddress.TryCreate(value, out var address) || address.Address != value || address.DisplayName.Length != 0 ||
            !address.Host.Contains('.'))
            throw new InvalidDataException("Проверьте адрес электронной почты.");
        return value.ToLowerInvariant();
    }

    private static string NormalizeNickname(string? input)
    {
        var value = input?.Trim().Normalize();
        if (value is not { Length: >= 2 and <= 32 } || !value.All(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_' or '.'))
            throw new InvalidDataException("Ник должен содержать от 2 до 32 букв, цифр, пробелов или знаков -_.");
        return value;
    }

    private static void ValidatePassword(string? password)
    {
        if (!AccountPasswordPolicy.Accepts(password))
            throw new InvalidDataException(AccountPasswordPolicy.Error);
    }

    private void Replace(int index, StoredAccount updated)
    {
        var copy = (StoredAccount[])accounts.Clone();
        copy[index] = updated;
        Save(copy);
    }

    private static StoredAccount[] ReadAccounts(string file)
    {
        using var stream = File.OpenRead(file);
        var loaded = JsonSerializer.Deserialize<StoredAccount[]>(stream, CatalogStore.Json);
        if (loaded is null || loaded.Length > AccountLimit || loaded.Any(item => item is null || item.Id == Guid.Empty ||
            NormalizeEmail(item.Email) != item.Email || NormalizeNickname(item.Nickname) != item.Nickname ||
            item.PasswordHash is not { Length: >= 40 and <= 256 }) ||
            loaded.Select(item => item.Id).Distinct().Count() != loaded.Length ||
            loaded.Select(item => item.Email).Distinct(StringComparer.Ordinal).Count() != loaded.Length ||
            loaded.Select(item => item.Nickname).Distinct(StringComparer.OrdinalIgnoreCase).Count() != loaded.Length)
            throw new InvalidDataException("Файл аккаунтов повреждён.");
        return loaded;
    }

    private void Save(StoredAccount[] next)
    {
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, CatalogStore.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            accounts = next;
        }
        finally { File.Delete(temporary); }
    }

    private sealed record EmailChallenge(byte[] Hash, DateTimeOffset SentAt, DateTimeOffset Expires, int Attempts);
    private sealed record SessionTicket(Guid AccountId, DateTimeOffset Expires);
}
