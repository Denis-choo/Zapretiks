using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Zapretiks.Core;

namespace Zapretiks.CatalogServer;

internal sealed class CatalogKeys
{
    private readonly byte[] moderator;
    private readonly List<(string Name, byte[] Digest)> authors = [];

    public CatalogKeys(IConfiguration section)
    {
        moderator = ReadKey(section["ModeratorToken"]);
        foreach (var item in section.GetSection("Authors").GetChildren())
        {
            var name = item["Name"]?.Trim();
            if (name is not { Length: > 0 and <= 100 } || name.Any(char.IsControl) ||
                authors.Any(author => author.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("У каждого автора должно быть своё имя длиной до 100 символов.");

            var digest = ReadKey(item["Token"]);
            if (CryptographicOperations.FixedTimeEquals(digest, moderator) ||
                authors.Any(author => CryptographicOperations.FixedTimeEquals(digest, author.Digest)))
                throw new InvalidDataException("Выдайте модератору и каждому автору отдельный ключ.");
            authors.Add((name, digest));
        }
        if (authors.Count == 0)
            throw new InvalidDataException("Добавьте хотя бы одного автора в настройку Catalog:Authors.");
    }

    public string? Author(HttpRequest request)
    {
        var digest = BearerDigest(request);
        if (digest != null)
        {
            foreach (var author in authors)
                if (CryptographicOperations.FixedTimeEquals(digest, author.Digest))
                    return author.Name;
        }
        return null;
    }

    public bool CanModerate(HttpRequest request) => BearerDigest(request) is { } digest &&
        CryptographicOperations.FixedTimeEquals(digest, moderator);

    private static byte[]? BearerDigest(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var header) ||
            !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            !CommunityPublication.IsValidKey(header.Parameter)) return null;
        return SHA256.HashData(Encoding.ASCII.GetBytes(header.Parameter!));
    }

    private static byte[] ReadKey(string? value) => CommunityPublication.IsValidKey(value)
        ? SHA256.HashData(Encoding.ASCII.GetBytes(value!))
        : throw new InvalidDataException("Для Catalog:ModeratorToken и каждого Catalog:Authors:N:Token задайте отдельный ключ из 32–128 символов A–Z, a–z, 0–9, '-' или '_'.");

}
