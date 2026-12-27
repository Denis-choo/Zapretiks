using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

internal interface ICatalogSessionStore
{
    CatalogLogin? Read();
    void Write(CatalogLogin? session);
}

public sealed partial class CommunityCatalogClient
{
    private readonly object sessionLock = new();
    private ICatalogSessionStore? store;
    private volatile CatalogLogin? login;
    internal event Action? SessionExpired;

    internal void RestoreFrom(ICatalogSessionStore storage)
    {
        lock (sessionLock)
        {
            if (authorToken is not null || store is not null || login is not null)
                throw new InvalidOperationException("Сеанс уже настроен.");
            store = storage;
            login = store.Read();
        }
    }

    private void SetLogin(CatalogLogin value)
    {
        lock (sessionLock)
        {
            login = value;
            store?.Write(login);
        }
    }

    // Only the session that sent the request may be updated by its response.
    private void SetAccount(CatalogLogin owner, CatalogAccount account)
    {
        if (owner.Account.Id != account.Id)
            throw new InvalidDataException("Сервер вернул другой аккаунт.");
        lock (sessionLock)
        {
            if (!ReferenceEquals(login, owner) || owner.Account == account) return;
            login = owner with { Account = account };
            store?.Write(login);
        }
    }

    private void ForgetLogin(string? token, bool expired)
    {
        if (token is null) return;
        lock (sessionLock)
        {
            if (login?.Token != token) return;
            login = null;
            store?.Write(null);
        }
        if (expired) SessionExpired?.Invoke();
    }

    internal async Task RefreshAccountAsync(CancellationToken token = default)
    {
        var current = login;
        if (current is null) return;
        var account = await SendAccountAsync<CatalogAccount>(HttpMethod.Get, "api/account/me", null, true, token,
            current).ConfigureAwait(false);
        if (account is not null) SetAccount(current, account);
    }
}
