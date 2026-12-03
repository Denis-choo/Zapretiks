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
internal sealed record CatalogEntry(string LocalId, Submission Latest, [property: JsonRequired] SolutionProfile? Published);
internal sealed record SubmissionResult(Guid Id, string Status);
internal enum ReviewResult { Saved, Missing, Conflict }

internal sealed class CatalogStore : IDisposable
{
    internal const int MaxEntries = 256;
    internal const int MaxPublishedBytes = 8 * 1024 * 1024;
    internal const int MaxStoreBytes = 24 * 1024 * 1024;
    private readonly string path;
    private readonly FileStream processLock;
    private readonly object writeLock = new();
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

    public CatalogStore(string directory)
    {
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
    public Submission[] Pending() => entries.Select(entry => entry.Latest)
        .Where(submission => submission.Status == "pending").ToArray();
    public AuthorSubmission[] ForAuthor(string author) => entries
        .Where(entry => string.Equals(entry.Latest.Solution.Author, author, StringComparison.Ordinal))
        .Select(entry => new AuthorSubmission(entry.LocalId, entry.Latest.Id, entry.Latest.Solution.Name,
            entry.Latest.Status, entry.Latest.RejectionReason)).ToArray();

    public (SubmissionResult Receipt, bool Created) Submit(SolutionProfile input, string author)
    {
        if (input.IsDemo || input.IsVerified || input.ReportUrl != null)
            throw new InvalidDataException("На модерацию можно отправить собственное решение с адресами.");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var normalized = ProfileValidation.Normalize(input with { Author = author, Source = CommunityPublication.Source, UpdatedAt = today });
        if (!CommunityPublication.HasAddresses(normalized))
            throw new InvalidDataException("Добавьте в решение хотя бы один домен, IP-адрес или исключение.");

        lock (writeLock)
        {
            int index = Array.FindIndex(entries, entry => entry.Latest.Solution.Author.Equals(author, StringComparison.Ordinal) &&
                entry.LocalId.Equals(normalized.Id, StringComparison.OrdinalIgnoreCase));
            var previous = index < 0 ? null : entries[index];
            if (previous is null && entries.Length >= MaxEntries)
                throw new CatalogCapacityException();

            var existing = previous?.Latest;
            var solution = normalized with { Id = existing?.Solution.Id ?? $"community-{Guid.NewGuid():N}" };
            // A retry can arrive on another day, or after the moderator has already made a decision.
            if (existing != null && SameContent(existing.Solution, solution))
                return (new(existing.Id, existing.Status), false);

            var submission = new Submission(Guid.NewGuid(), "pending", solution);
            var entry = new CatalogEntry(normalized.Id, submission, previous?.Published);
            var next = index < 0 ? [.. entries, entry] : (CatalogEntry[])entries.Clone();
            if (index >= 0) next[index] = entry;
            Save(next);
            return (new(submission.Id, submission.Status), true);
        }
    }

    public ReviewResult Review(Guid id, bool approve, string? rejectionReason = null)
    {
        lock (writeLock)
        {
            int index = Array.FindIndex(entries, entry => entry.Latest.Id == id);
            if (index < 0) return ReviewResult.Missing;
            var entry = entries[index];
            var target = approve ? "approved" : "rejected";
            if (entry.Latest.Status == target) return ReviewResult.Saved;
            if (entry.Latest.Status != "pending") return ReviewResult.Conflict;

            var next = (CatalogEntry[])entries.Clone();
            next[index] = entry with
            {
                Latest = entry.Latest with { Status = target, RejectionReason = approve ? null : rejectionReason },
                Published = approve ? entry.Latest.Solution : entry.Published
            };
            if (approve && JsonSerializer.SerializeToUtf8Bytes(Published(next), Json).Length > MaxPublishedBytes)
                throw new CatalogCapacityException();
            Save(next);
            return ReviewResult.Saved;
        }
    }

    private static bool SameContent(SolutionProfile previous, SolutionProfile candidate)
    {
        // Record equality compares the arrays by reference. Compare normalized wire representations.
        var comparable = candidate with { UpdatedAt = previous.UpdatedAt };
        return JsonSerializer.SerializeToUtf8Bytes(previous, Json).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(comparable, Json));
    }

    private static SolutionProfile[] Published(CatalogEntry[] snapshot) => snapshot
        .Select(entry => entry.Published).OfType<SolutionProfile>()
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
