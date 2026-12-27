using System.Globalization;
using System.Windows;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed record CommentRow(SolutionComment Post, bool CanRemove, int Depth, bool ParentVisible)
{
    public string Initial => string.IsNullOrWhiteSpace(Post.Author) ? "?" :
        StringInfo.GetNextTextElement(Post.Author.Trim()).ToUpperInvariant();
    public string TimeLabel => Post.CreatedAt.LocalDateTime.ToString(
        Post.CreatedAt.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "d MMM yyyy, HH:mm");
    public Thickness Indent => new(Math.Min(Depth, 2) * 32, 0, 0, 0);
    public string? ReplyLabel => Post.ParentId is null ? null
        : ParentVisible ? null
        : string.IsNullOrEmpty(Post.Quote) ? "Исходный комментарий удалён"
        : $"@{Post.ReplyTo}   {Post.Quote}";
    public bool ShowContext => ReplyLabel is not null;
}

// The API pages by descending id. Display order must never be used as the page cursor.
internal sealed class CommentThread
{
    private readonly Dictionary<long, SolutionComment> messages = [];
    public IReadOnlyList<CommentRow> Rows { get; private set; } = [];
    public long? OldestId => messages.Count == 0 ? null : messages.Keys.Min();
    public bool HasMore { get; private set; }

    public void Clear()
    {
        messages.Clear();
        Rows = [];
        HasMore = false;
    }

    public void Update(SolutionDiscussion page, CatalogAccount? viewer, bool olderPage = false,
        bool preserveOlder = false, long deletedId = 0)
    {
        // A vote or a new message returns the newest page, even when replying several pages back.
        if (!olderPage)
        {
            if (preserveOlder && page.HasMore && page.Posts.Length > 0 && messages.ContainsKey(page.Posts.Min(p => p.Id)))
            {
                var boundary = page.Posts.Min(p => p.Id);
                foreach (var id in messages.Keys.Where(id => id >= boundary).ToArray()) messages.Remove(id);
            }
            else Clear();
        }
        if (olderPage || messages.Count == 0) HasMore = page.HasMore;
        foreach (var post in page.Posts) messages[post.Id] = post;
        if (deletedId != 0)
        {
            messages.Remove(deletedId);
            foreach (var reply in messages.Values.Where(p => p.ParentId == deletedId).ToArray())
                messages[reply.Id] = reply with { Quote = null, ReplyTo = null };
        }

        // Parents always have lower ids. Enforcing this also prevents cyclic reply chains.
        var branches = messages.Values.OrderBy(p => p.Id).ToLookup(p =>
            p.ParentId is long id && id < p.Id && messages.ContainsKey(id) ? (long?)id : null);
        var pending = new Stack<(SolutionComment Post, int Depth)>();
        foreach (var root in branches[null]) pending.Push((root, 0));

        var rows = new List<CommentRow>(messages.Count);
        while (pending.TryPop(out var next))
        {
            var (post, depth) = next;
            var canRemove = viewer is not null && (viewer.IsAdministrator || viewer.Id == post.AuthorId);
            rows.Add(new CommentRow(post, canRemove, depth, depth > 0 && rows[^1].Post.Id == post.ParentId));
            // Stack order puts the earliest reply first, immediately under its parent.
            foreach (var child in branches[post.Id].Reverse()) pending.Push((child, depth + 1));
        }
        Rows = rows;
    }
}
