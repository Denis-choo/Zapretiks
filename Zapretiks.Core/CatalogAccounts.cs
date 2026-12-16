namespace Zapretiks.Core;

public sealed record CatalogAccount(Guid Id, string Email, string Nickname, string? Avatar, bool IsAdministrator);
public sealed record CatalogLogin(string Token, CatalogAccount Account);
public sealed record CatalogAuthor(Guid Id, string Nickname, string? Avatar, bool IsProjectAuthor);
public sealed record CatalogPublicationInfo(string Id, Guid? AuthorId, string Author, bool IsProjectAuthor,
    DateTimeOffset? PublishedAt, double? Rating, int RatingCount);
public sealed record CatalogReviewItem(Guid Id, SolutionProfile Solution);
public sealed record CatalogOwnPublication(string LocalId, string Status, string? RejectionReason, SolutionProfile Solution);

public sealed record AccountEmail(string Email);
public sealed record AccountCredentials(string Email, string Password);
public sealed record AccountRegistration(string Email, string Code, string Password, string Nickname);
public sealed record AccountPasswordReset(string Email, string Code, string Password);
public sealed record AccountProfileChange(string Nickname, string? Avatar);
public sealed record CatalogRating(int Value);
