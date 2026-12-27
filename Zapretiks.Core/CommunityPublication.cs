namespace Zapretiks.Core;

public enum SubmissionStatus { Pending, Approved, Rejected }

public sealed record AuthorSubmission(string LocalId, SubmissionStatus Status, string? RejectionReason);

public interface ICommunityCatalog
{
    bool CanSubmit { get; }
    bool CanPublishDirectly => false;
    Task<IReadOnlyList<SolutionProfile>> LoadPublishedAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuthorSubmission>> LoadMySubmissionsAsync(CancellationToken cancellationToken = default);
    Task<SubmissionStatus> SubmitAsync(SolutionProfile solution, CancellationToken cancellationToken = default);
}

public static class CommunityPublication
{
    public const string Source = "Каталог сообщества";

    public static bool IsValidKey(string? value) => value is { Length: >= 32 and <= 128 } &&
        value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public static bool HasAddresses(SolutionProfile solution) =>
        solution.IncludeDomains.Length + solution.ExcludeDomains.Length +
        solution.IncludeNetworks.Length + solution.ExcludeNetworks.Length > 0;
}
