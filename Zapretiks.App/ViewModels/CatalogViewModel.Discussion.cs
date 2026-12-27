using System.Windows;
using System.Windows.Input;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed partial class CatalogViewModel
{
    private int discussionId;
    private bool discussing;
    private string? discussionError;
    private string comment = "";
    // Keep unsent text in this session only, isolated by account and publication.
    private readonly Dictionary<(Guid User, string Solution), (string Text, SolutionComment? Reply)> drafts = [];
    private SolutionComment? replying;
    private SolutionDiscussion? thread;
    private readonly CommentThread comments = new();

    public bool HasDiscussion => SelectedItem?.Publication?.RulesId is not null && WebCatalog is { UsesTatNet: true };
    public bool CanComment => HasDiscussion && WebCatalog?.Account is not null;
    public bool NeedsLogin => HasDiscussion && !CanComment;
    public bool CanVote => CanComment && WebCatalog?.Account?.Id != SelectedItem?.Publication?.AuthorId;
    public bool IsDiscussing => discussing;
    public string? DiscussionError => discussionError;
    public string Comment
    {
        get => comment;
        set
        {
            if (!Set(ref comment, value)) return;
            Raise(nameof(ShowCommentLength));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool ShowCommentLength => Comment.Length >= 1000;
    public bool LoadingComments => discussing && thread is null;
    public string CommentCount => thread is null ? "…" : MorePosts ? $"{Posts.Count}+" : Posts.Count.ToString();
    public string LikeHint => VoteHint(Liked, "лайк");
    public string DislikeHint => VoteHint(Disliked, "дизлайк");

    private string VoteHint(bool selected, string reaction) => NeedsLogin ? $"Войти, чтобы поставить {reaction}"
        : !CanVote ? "Своё решение оценивать нельзя" : selected ? $"Убрать {reaction}" : $"Поставить {reaction}";

    public string? ReplyName => replying is null ? null : $"Ответ для {replying.Author}";
    public string? ReplyExcerpt => replying?.Message.ReplaceLineEndings(" ");
    public string CommentPlaceholder => IsReplying ? "Написать ответ…" : "Написать комментарий…";
    public bool IsReplying => replying is not null;
    public IReadOnlyList<CommentRow> Posts => comments.Rows;
    public bool EmptyThread => thread is not null && Posts.Count == 0 && !discussing;
    public bool MorePosts => comments.HasMore;
    public bool Liked => thread?.MyVote == 1;
    public bool Disliked => thread?.MyVote == -1;
    public int Likes => thread?.Likes ?? SelectedItem?.Publication?.Likes ?? 0;
    public int Dislikes => thread?.Dislikes ?? SelectedItem?.Publication?.Dislikes ?? 0;
    public ICommand VoteCommand { get; private set; } = null!;
    public ICommand ReplyCommand { get; private set; } = null!;
    public ICommand CancelReplyCommand { get; private set; } = null!;
    public ICommand PostCommand { get; private set; } = null!;
    public ICommand DeleteCommentCommand { get; private set; } = null!;
    public ICommand MoreCommand { get; private set; } = null!;
    public ICommand RefreshDiscussionCommand { get; private set; } = null!;

    private void ConfigureDiscussion()
    {
        ReplyCommand = session.Command(p =>
        {
            if (p is CommentRow row) { replying = row.Post; RaiseDiscussion(); }
            return Task.CompletedTask;
        }, _ => CanComment && !discussing);
        CancelReplyCommand = session.Action(() => { replying = null; RaiseDiscussion(); });
        RefreshDiscussionCommand = session.Command(() => DiscussAsync(), () => HasDiscussion && !discussing);
        MoreCommand = session.Command(() => DiscussAsync("more"), () => MorePosts && !discussing);
        VoteCommand = session.Command(p => DiscussAsync(p as string == "up" ? "up" : "down"),
            _ => CanVote && !discussing && thread is not null);
        PostCommand = session.Command(() => DiscussAsync("post"), () => CanComment && !discussing &&
            !string.IsNullOrWhiteSpace(Comment) && Comment.Length <= 1200);
        DeleteCommentCommand = session.Command(p => p is CommentRow { CanRemove: true } row &&
            session.Dialogs.ConfirmCommentRemoval(row.Post)
                ? DiscussAsync("delete", row.Post.Id) : Task.CompletedTask, _ => CanComment && !discussing);
    }

    private void RememberDraft()
    {
        if (CanComment && !discussing && WebCatalog?.Account is { } user &&
            SelectedItem is { } row && !string.IsNullOrWhiteSpace(Comment))
            drafts[(user.Id, row.Id)] = (Comment, replying);
    }

    private void ResetDetails()
    {
        ++discussionId;
        installationResult = null;
        comments.Clear();
        thread = null;
        Comment = "";
        replying = null;
        if (IsDetailOpen && CanComment && WebCatalog?.Account is { } user &&
            SelectedItem is { } row && drafts.Remove((user.Id, row.Id), out var draft))
        {
            Comment = draft.Text;
            replying = draft.Reply;
        }
        discussing = false;
        discussionError = null;
        RaiseDiscussion();
        _ = PrepareInstallAsync();
        if (IsDetailOpen && HasDiscussion) _ = DiscussAsync();
    }

    private async Task DiscussAsync(string action = "read", long deleteId = 0)
    {
        if (discussing || !IsDetailOpen || WebCatalog is not { } client || SelectedItem is not { } row ||
            row.Publication?.RulesId is not Guid revision) return;
        var id = ++discussionId;
        var account = client.Account;
        discussing = true;
        discussionError = null;
        RaiseDiscussion();
        try
        {
            if (action == "delete")
            {
                await client.DeleteCommentAsync(row.Id, deleteId);
                if (id != discussionId) return;
                if (replying?.Id == deleteId) replying = null;
            }
            int choice = action == "up" ? 1 : -1;
            var result = action switch
            {
                "post" => await client.CommentAsync(row.Id, Comment.Trim(), replying?.Id),
                "up" or "down" => await client.VoteAsync(row.Id, revision, thread?.MyVote == choice ? 0 : choice),
                "more" => await client.DiscussionAsync(row.Id, comments.OldestId),
                _ => await client.DiscussionAsync(row.Id)
            };
            if (id != discussionId || account != client.Account) return;
            if (result is null || result.Posts is null) throw new InvalidOperationException("Комментарии недоступны.");
            if (action == "post") { Comment = ""; replying = null; }
            if (result.RulesId != revision)
            {
                thread = null;
                comments.Clear();
                throw new InvalidOperationException("Вышла новая версия решения. Обновите каталог.");
            }
            thread = result;
            comments.Update(result, account, olderPage: action == "more",
                preserveOlder: action is "post" or "up" or "down" or "delete", deletedId: deleteId);
            if (row.Publication.Likes != result.Likes || row.Publication.Dislikes != result.Dislikes)
            {
                var copy = new Dictionary<string, CatalogPublicationInfo>(metadata,StringComparer.OrdinalIgnoreCase);
                copy[row.Id] = row.Publication with { Likes = result.Likes, Dislikes = result.Dislikes,
                    RatingCount = result.Likes + result.Dislikes };
                metadata = copy;
                Refresh();
            }
        }
        catch (Exception ex)
        {
            if (id == discussionId) discussionError = ex is InvalidOperationException or UnauthorizedAccessException
                ? ex.Message : "Не удалось загрузить комментарии. Повторите попытку.";
        }
        finally
        {
            if (id == discussionId) { discussing = false; RaiseDiscussion(); }
        }
    }

    private void RaiseDiscussion()
    {
        foreach (var name in new[] { nameof(Posts),nameof(CanComment),nameof(NeedsLogin),nameof(CanVote),
            nameof(HasDiscussion),nameof(EmptyThread),nameof(Likes),nameof(Dislikes),nameof(Liked),
            nameof(Disliked),nameof(MorePosts),nameof(IsReplying),nameof(ReplyName),nameof(ReplyExcerpt),
            nameof(CommentPlaceholder),nameof(DiscussionError),
            nameof(LoadingComments), nameof(CommentCount), nameof(LikeHint), nameof(DislikeHint),
            nameof(IsDiscussing) }) Raise(name);
        CommandManager.InvalidateRequerySuggested();
    }
}
