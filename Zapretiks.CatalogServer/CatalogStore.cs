using System.Text.Json;
using System.Text.Json.Serialization;
using Zapretiks.Core;

namespace Zapretiks.CatalogServer;

internal sealed record Submission(Guid Id, string Status, SolutionProfile Solution,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RejectionReason = null)
{
    public static string NormalizeRejectionReason(string? reason)
    {
        if (reason is null || reason.Any(char.IsControl) || reason.Trim() is not { Length: >= 1 and <= 500 } trimmed)
            throw new InvalidDataException("Причина отказа должна содержать от 1 до 500 символов без управляющих знаков.");
        return trimmed;
    }
}

internal sealed record RejectionRequest(string Reason);
internal sealed record AuthorSubmission(string LocalId, Guid Id, string Name, string Status, string? RejectionReason);
internal sealed record CatalogEntry(string LocalId, Submission Latest, [property: JsonRequired] SolutionProfile? Published,
    Guid? AccountId = null, DateTimeOffset? PublishedAt = null, Dictionary<Guid, int>? Ratings = null,
    DateTimeOffset? RemovedAt = null);
internal sealed record SubmissionResult(Guid Id, string Status);
internal sealed class PublicationLimitException : Exception;
internal enum ReviewResult { Saved, Missing, Conflict }

internal sealed class CatalogStore : IDisposable
{
    internal const int MaxEntries = 256;
    internal const int MaxPublishedBytes = 8 * 1024 * 1024;
    internal const int MaxStoreBytes = 24 * 1024 * 1024;
    private readonly string path;
    private readonly FileStream processLock;
    private readonly object writeLock = new();
    private readonly bool reviewKeySubmissions;
    private readonly Dictionary<string, Queue<DateTimeOffset>> recentPublications = new(StringComparer.OrdinalIgnoreCase);
    // Published snapshots are replaced only after an atomic save. Readers never edit them.
    private volatile CatalogEntry[] entries;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
        Converters = { new JsonStringEnumConverter<ProfileCategory>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public CatalogStore(string directory, bool reviewKeySubmissions = false)
    {
        this.reviewKeySubmissions = reviewKeySubmissions;
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, CatalogSnapshot.FileName);
        processLock = CatalogSnapshot.LockDirectory(directory);
        try
        {
            try
            {
                entries = CatalogSnapshot.Read(path);
            }
            catch (FileNotFoundException)
            {
                entries = [];
                Save(entries);
            }
        }
        catch
        {
            processLock.Dispose();
            throw;
        }
    }

    public SolutionProfile[] Published() => Published(entries);
    public Submission[] Pending() => entries.Where(entry => entry.RemovedAt is null).Select(entry => entry.Latest)
        .Where(submission => submission.Status == "pending").ToArray();
    public AuthorSubmission[] ForAuthor(string author, Guid? accountId = null) => entries
        .Where(entry => BelongsTo(entry, author, accountId))
        .Select(entry => new AuthorSubmission(entry.LocalId, entry.Latest.Id, entry.Latest.Solution.Name,
            entry.RemovedAt is null ? entry.Latest.Status : "rejected",
            entry.RemovedAt is null ? entry.Latest.RejectionReason : "Решение снято администратором.")).ToArray();

    public CatalogOwnPublication[] ForAccount(Guid accountId) => entries.Where(entry => entry.AccountId == accountId)
        .Select(entry => new CatalogOwnPublication(entry.LocalId, entry.RemovedAt is null ? entry.Latest.Status : "removed",
            entry.Latest.RejectionReason, entry.Latest.Solution)).ToArray();

    public (SubmissionResult Receipt, bool Created) Submit(SolutionProfile input, string author,
        Guid? accountId = null)
    {
        if (input.IsDemo || input.IsVerified || input.ReportUrl != null)
            throw new InvalidDataException("Опубликовать можно своё решение с адресами.");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var normalized = ProfileValidation.Normalize(input with { Author = author, Source = CommunityPublication.Source, UpdatedAt = today });
        if (!CommunityPublication.HasAddresses(normalized))
            throw new InvalidDataException("Добавьте в решение хотя бы один домен, IP-адрес или исключение.");

        lock (writeLock)
        {
            int index = Array.FindIndex(entries, entry => BelongsTo(entry, author, accountId) &&
                entry.LocalId.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));
            var previous = index < 0 ? null : entries[index];
            if (previous?.RemovedAt is not null)
                throw new InvalidDataException("Публикация снята администратором.");
            if (previous is null && entries.Length >= MaxEntries)
                throw new CatalogCapacityException();

            var existing = previous?.Latest;
            var solution = normalized with { Id = existing?.Solution.Id ?? $"community-{Guid.NewGuid():N}" };
            // A standalone server may still opt into the legacy key-based import queue.
            bool publishImmediately = accountId.HasValue || !reviewKeySubmissions;
            if (existing != null && !(publishImmediately && existing.Status == "pending") && SameContent(existing.Solution, solution))
                return (new(existing.Id, existing.Status), false);

            var now = DateTimeOffset.UtcNow;
            var publisher = accountId?.ToString("N") ?? author;
            if (!recentPublications.TryGetValue(publisher, out var recent)) recent = new();
            while (recent.Count > 0 && recent.Peek() <= now.AddMinutes(-1)) recent.Dequeue();
            if (publishImmediately && recent.Count >= 3) throw new PublicationLimitException();

            var submission = new Submission(Guid.NewGuid(), publishImmediately ? "approved" : "pending", solution);
            var entry = new CatalogEntry(normalized.Id, submission, publishImmediately ? solution : previous?.Published,
                accountId, publishImmediately ? now : previous?.PublishedAt, previous?.Ratings);
            var next = index < 0 ? [.. entries, entry] : (CatalogEntry[])entries.Clone();
            if (index >= 0) next[index] = entry;
            if (publishImmediately) CheckPublishedSize(next);
            Save(next);
            if (publishImmediately)
            {
                recent.Enqueue(now);
                recentPublications[publisher] = recent;
            }
            return (new(submission.Id, submission.Status), true);
        }
    }

    public ReviewResult Review(Guid id, bool approve, string? rejectionReason = null)
    {
        lock (writeLock)
        {
            int index = Array.FindIndex(entries, entry => entry.Latest.Id == id);
            if (index < 0 || entries[index].RemovedAt is not null) return ReviewResult.Missing;
            var entry = entries[index];
            var target = approve ? "approved" : "rejected";
            if (entry.Latest.Status == target) return ReviewResult.Saved;
            if (entry.Latest.Status != "pending") return ReviewResult.Conflict;

            var next = (CatalogEntry[])entries.Clone();
            next[index] = entry with
            {
                Latest = entry.Latest with { Status = target, RejectionReason = approve ? null : rejectionReason },
                Published = approve ? entry.Latest.Solution : entry.Published,
                PublishedAt = approve ? DateTimeOffset.UtcNow : entry.PublishedAt
            };
            if (approve) CheckPublishedSize(next);
            Save(next);
            return ReviewResult.Saved;
        }
    }

    public CatalogPublicationInfo[] Metadata(AccountStore? accounts) => entries
        .Where(entry => entry.RemovedAt is null && entry.Published is not null)
        .Select(entry =>
        {
            var solution = entry.Published!;
            var author = entry.AccountId is { } id ? accounts?.FindAuthor(id) : null;
            var reviews = entry.Ratings is { Count: > 0 } ? entry.Ratings : null;
            return new CatalogPublicationInfo(solution.Id, author?.Id, author?.Nickname ?? solution.Author,
                author?.IsProjectAuthor == true, entry.PublishedAt, reviews?.Values.Average(), reviews?.Count ?? 0);
        }).ToArray();

    public bool Rate(string id, Guid accountId, int value)
    {
        if (value is < 1 or > 5) throw new InvalidDataException("Выберите оценку от 1 до 5.");
        lock (writeLock)
        {
            var index = Array.FindIndex(entries, entry => entry.Published?.Id == id && entry.RemovedAt is null);
            if (index < 0) return false;
            var entry = entries[index];
            if (entry.AccountId == accountId) throw new InvalidDataException("Оценивать можно решения других авторов.");
            var ratings = entry.Ratings is null ? new() : new Dictionary<Guid, int>(entry.Ratings);
            if (ratings.TryGetValue(accountId, out var existing) && existing == value) return true;
            ratings[accountId] = value;
            var next = (CatalogEntry[])entries.Clone();
            next[index] = entry with { Ratings = ratings };
            Save(next);
            return true;
        }
    }

    public bool RemovePublication(string id)
    {
        lock (writeLock)
        {
            var index = Array.FindIndex(entries, entry => entry.Published?.Id == id);
            if (index < 0) return false;
            if (entries[index].RemovedAt is not null) return true;
            var next = (CatalogEntry[])entries.Clone();
            next[index] = next[index] with { RemovedAt = DateTimeOffset.UtcNow };
            Save(next);
            return true;
        }
    }

    private static bool BelongsTo(CatalogEntry entry, string author, Guid? accountId) => accountId is not null
        ? entry.AccountId == accountId
        : entry.AccountId is null && entry.Latest.Solution.Author.Equals(author, StringComparison.Ordinal);

    private static void CheckPublishedSize(CatalogEntry[] snapshot)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(Published(snapshot), Json).Length > MaxPublishedBytes)
            throw new CatalogCapacityException();
    }

    private static bool SameContent(SolutionProfile previous, SolutionProfile candidate)
    {
        // Record equality compares the arrays by reference. Compare normalized wire representations.
        var comparable = candidate with { UpdatedAt = previous.UpdatedAt };
        return JsonSerializer.SerializeToUtf8Bytes(previous, Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(comparable, Json));
    }

    private static SolutionProfile[] Published(CatalogEntry[] snapshot) => snapshot
        .Where(entry => entry.RemovedAt is null).Select(entry => entry.Published).OfType<SolutionProfile>()
        .OrderByDescending(solution => solution.UpdatedAt).ThenBy(solution => solution.Name, StringComparer.Ordinal).ToArray();

    private void Save(CatalogEntry[] next)
    {
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json);
                if (stream.Length > MaxStoreBytes) throw new CatalogCapacityException();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            entries = next;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose() => processLock.Dispose();
}

internal sealed class CatalogCapacityException : Exception
{
    public CatalogCapacityException() : base("Каталог достиг лимита размера. Обратитесь к владельцу сервера.") { }
}
