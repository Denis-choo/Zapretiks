using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App;

// Kept separately from exportable settings, public catalog snapshots and the installation folder.
internal sealed class WindowsCatalogSession(string directory, Uri endpoint) : ICatalogSessionStore
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly string file = Path.Combine(directory, "catalog-account.v1.dat");
    private readonly byte[] purpose = Encoding.UTF8.GetBytes("Zapretiks/account/v1/" + endpoint.AbsoluteUri);

    public CatalogLogin? Read()
    {
        try
        {
            using var stream = File.OpenRead(file);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var blob = new byte[stream.Length];
            stream.ReadExactly(blob);
            var data = ProtectedData.Unprotect(blob, purpose, DataProtectionScope.CurrentUser);
            try
            {
                var saved = JsonSerializer.Deserialize<CatalogLogin>(data);
                return saved?.Account is { Id: var id, Nickname.Length: > 0, Email.Length: > 0 }
                    && id != Guid.Empty && CommunityPublication.IsValidKey(saved.Token) ? saved : null;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception e) when (StorageError(e)) { return null; }
    }

    public void Write(CatalogLogin? session)
    {
        // A broken or read-only Windows profile must not prevent a normal online sign-in.
        try
        {
            if (session is null)
            {
                File.Delete(file);
                return;
            }
            var data = JsonSerializer.SerializeToUtf8Bytes(session);
            byte[] blob;
            try { blob = ProtectedData.Protect(data, purpose, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(data); }
            if (blob.Length > MaxBytes) throw new InvalidDataException();
            Directory.CreateDirectory(directory);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, blob);
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (StorageError(e))
        {
            // Never reuse a previous user's ticket after a failed replacement.
            try { File.Delete(file); }
            catch (Exception cleanup) when (StorageError(cleanup)) { }
        }
    }

    private static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException or InvalidDataException or System.Security.SecurityException;
}
