namespace Zapretiks.Core;

public sealed record CatalogAccount(Guid Id, string Email, string Nickname, string? Avatar, bool IsAdministrator);
public sealed record CatalogLogin(string Token, CatalogAccount Account);
public sealed record CatalogAuthor(Guid Id, string Nickname, string? Avatar, bool IsProjectAuthor);
public sealed record CatalogPublicationInfo(string Id, Guid? AuthorId, string Author, bool IsProjectAuthor,
    DateTimeOffset? PublishedAt, double? Rating, int RatingCount)
{
    public DateTimeOffset? CreatedAt { get; init; }
    public Guid? RulesId { get; init; }
    public int Likes { get; init; }
    public int Dislikes { get; init; }
    public int Votes => Likes + Dislikes;
    public double Score => Votes == 0 ? -1 : (Likes + 1d) / (Votes + 2d);
}

public sealed record SolutionComment(long Id, Guid AuthorId, string Author, bool IsAuthor, string Message,
    DateTimeOffset CreatedAt, long? ParentId, string? ReplyTo, string? Quote);

public sealed record SolutionDiscussion(Guid RulesId, int MyVote, int Likes, int Dislikes,
    SolutionComment[] Posts, bool HasMore);
public sealed record CatalogReviewItem(Guid Id, SolutionProfile Solution);
public sealed record CatalogOwnPublication(string LocalId, string Status, string? RejectionReason, SolutionProfile Solution);

public static class AccountPasswordPolicy
{
    public const int MinimumLength = 8;
    public const int MaximumLength = 128;
    public static bool Accepts(string? password) => password is { Length: >= MinimumLength and <= MaximumLength };
    public static string Hint => $"{MinimumLength}–{MaximumLength} символов";
    public static string Error => $"Пароль должен содержать от {MinimumLength} до {MaximumLength} символов.";
}

public sealed class EmailAlreadyRegisteredException()
    : InvalidOperationException("Этот адрес уже зарегистрирован.");

public sealed record AccountEmail(string Email);
public sealed record AccountCredentials(string Email, string Password);
public sealed record AccountRegistration(string Email, string Code, string Password, string Nickname);
public sealed record AccountPasswordReset(string Email, string Code, string Password);
public sealed record AccountProfileChange(string Nickname, string? Avatar);
public sealed record CatalogRating(int Value);
