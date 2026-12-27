using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed record PublicCatalogSnapshot(SolutionProfile[] Solutions, CatalogPublicationInfo[] Metadata);

public sealed partial class CommunityCatalogClient
{
    public bool UsesTatNet => client.BaseAddress?.AbsoluteUri == TatNetCatalog.Url;

    // Cache only the anonymous, published view. Auth, drafts, moderation and writes always require a live connection.
    public async Task<(PublicCatalogSnapshot Snapshot, bool Offline)> LoadSnapshotAsync(
        string directory, CancellationToken token = default)
    {
        if (!UsesTatNet) throw new InvalidOperationException("Этот каталог не поддерживает локальную копию.");
        var file = Path.Combine(directory, "tatnet-public-v1.json");
        const int fileLimit = 12 * 1024 * 1024;
        PublicCatalogSnapshot snapshot;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/catalog/feed");
            snapshot = Validate(await ReadResponseAsync<PublicCatalogSnapshot>(request, fileLimit, token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            if (!File.Exists(file)) throw;
            await using var saved = ProfileJson.OpenRead(file, fileLimit);
            return (Validate(await ProfileJson.ReadAsync<PublicCatalogSnapshot>(saved, token).ConfigureAwait(false)), true);
        }
        try
        {
            Directory.CreateDirectory(directory);
            await ProfileJson.WriteAtomicAsync(file, snapshot, fileLimit, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Не удалось сохранить копию каталога: {0}", error.Message);
        }
        return (snapshot, false);
    }

    private static PublicCatalogSnapshot Validate(PublicCatalogSnapshot snapshot)
    {
        var items = ValidatePublications(snapshot.Solutions);
        var ids = items.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (snapshot.Metadata is null || snapshot.Metadata.Length != items.Length ||
            snapshot.Metadata.Any(info => info is null || !ids.Remove(info.Id) ||
                string.IsNullOrWhiteSpace(info.Author) || info.RatingCount < 0 || info.Likes < 0 || info.Dislikes < 0 || info.Rating is < 1 or > 5))
            throw new InvalidDataException("В каталоге не совпадают решения и их авторы.");
        return snapshot with { Solutions = items };
    }
}
