using System.Text.Json;
using Zapretiks.Core;

namespace Zapretiks.CatalogServer;

internal static class CatalogSnapshot
{
    internal const string FileName = "catalog.json";
    internal const string LockName = "catalog.lock";

    internal static FileStream LockDirectory(string directory) =>
        new(Path.Combine(directory, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    internal static CatalogEntry[] Read(string path)
    {
        using var stream = OpenRead(path);
        if (stream.Length > CatalogStore.MaxStoreBytes)
            throw new InvalidDataException("Хранилище каталога превышает лимит размера.");
        var entries = JsonSerializer.Deserialize<CatalogEntry[]>(stream, CatalogStore.Json);
        if (entries is null || entries.Length > CatalogStore.MaxEntries)
            throw new InvalidDataException("Некорректный список записей каталога.");

        var revisions = new HashSet<Guid>();
        var publicIds = new HashSet<Guid>();
        var localIds = new HashSet<(Guid? Account, string Author, string LocalId)>();
        foreach (var entry in entries)
        {
            if (entry?.Latest?.Solution is not { } solution || entry.Latest.Id == Guid.Empty ||
                !revisions.Add(entry.Latest.Id) || entry.Latest.Status is not ("pending" or "approved" or "rejected"))
                throw new InvalidDataException("В каталоге некорректная или повторная заявка.");
            if (entry.Latest.RejectionReason is { } reason &&
                (entry.Latest.Status != "rejected" || Submission.NormalizeRejectionReason(reason) != reason))
                throw new InvalidDataException("Некорректная причина отклонения заявки.");

            var id = ValidateSolution(solution, entry.LocalId);
            if (!publicIds.Add(id) || entry.AccountId == Guid.Empty ||
                !localIds.Add((entry.AccountId, entry.AccountId is null ? solution.Author : "", entry.LocalId.ToUpperInvariant())) ||
                entry.Ratings?.Any(rating => rating.Key == Guid.Empty || rating.Key == entry.AccountId || rating.Value is < 1 or > 5) == true)
                throw new InvalidDataException("В каталоге повторяется идентификатор решения.");

            if (entry.Published is { } published &&
                (ValidateSolution(published, entry.LocalId) != id || published.Id != solution.Id ||
                    entry.AccountId is null && published.Author != solution.Author))
                throw new InvalidDataException("Публикация и заявка принадлежат разным решениям.");
            if (entry.Latest.Status == "approved" && (entry.Published is null || !SameProfile(solution, entry.Published)))
                throw new InvalidDataException("Одобренная заявка не совпадает с опубликованной версией.");
        }

        var publications = entries.Where(entry => entry.RemovedAt is null).Select(entry => entry.Published).OfType<SolutionProfile>();
        if (JsonSerializer.SerializeToUtf8Bytes(publications, CatalogStore.Json).Length > CatalogStore.MaxPublishedBytes)
            throw new InvalidDataException("Публичный каталог превышает лимит размера.");
        return entries;
    }

    private static Guid ValidateSolution(SolutionProfile solution, string localId)
    {
        // Validate the author's local key using exactly the same schema as a new submission.
        var normalized = ProfileValidation.Normalize(solution with { Id = localId });
        const string prefix = "community-";
        if (solution.Id is null || !solution.Id.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(solution.Id[prefix.Length..], "N", out var id) || id == Guid.Empty ||
            normalized.Id != localId || solution.Source != CommunityPublication.Source ||
            solution.IsDemo || solution.IsVerified || solution.ReportUrl != null || !CommunityPublication.HasAddresses(normalized) ||
            !SameProfile(normalized with { Id = solution.Id }, solution))
            throw new InvalidDataException("В каталоге некорректное решение сообщества.");
        return id;
    }

    private static bool SameProfile(SolutionProfile left, SolutionProfile right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, CatalogStore.Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, CatalogStore.Json));
}
