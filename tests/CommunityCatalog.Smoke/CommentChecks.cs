using Zapretiks.App.ViewModels;
using Zapretiks.Core;

internal static partial class Program
{
    private static void CheckCommentThreads()
    {
        var user = new CatalogAccount(Guid.NewGuid(), "writer@example.test", "Иван", null, false);
        var discussion = new CommentThread();
        var revision = Guid.NewGuid();
        SolutionComment Post(long id, long? parent = null) =>
            new(id, id == 2 ? user.Id : Guid.Empty, "Имя", false, $"Текст {id}", DateTimeOffset.UtcNow,
                parent, "Собеседник", parent.HasValue ? "Цитата" : null);
        SolutionDiscussion Page(bool more, params SolutionComment[] messages) => new(revision, 0, 1, 0, messages, more);

        discussion.Update(Page(true, Post(5, 2), Post(4), Post(3, 1), Post(2, 1)), user);
        Check(discussion.OldestId == 2 && discussion.HasMore, "Загрузка использует минимальный id.");
        discussion.Update(Page(false, Post(2, 1), Post(1)), user, olderPage: true);
        Check(discussion.Rows.Select(x => x.Post.Id).SequenceEqual(new long[] { 4, 1, 2, 5, 3 }) &&
            discussion.Rows[2].CanRemove && !discussion.Rows[1].CanRemove &&
            discussion.Rows[3].Depth == 2 && !discussion.Rows[2].ShowContext && discussion.Rows[4].ShowContext &&
            discussion.OldestId == 1 && !discussion.HasMore, "Нарушена вложенность, порядок или права на удаление.");
        discussion.Update(Page(true, Post(6, 1), Post(5, 2), Post(4)), user, preserveOlder: true);
        Check(discussion.Rows[^1].Post.Id == 6 && discussion.Rows.Count == 6 && !discussion.HasMore,
            "Ответ на старое сообщение должен остаться в своей ветке.");
        discussion.Update(Page(true, Post(6, 1), Post(5, 2), Post(4)), user, preserveOlder: true, deletedId: 1);
        Check(discussion.Rows.Count == 5 && discussion.Rows.All(r => r.Post.ParentId != 1 || r.Post.Quote is null),
            "После удаления родителя осталась его цитата.");
        discussion.Update(Page(false, Post(2, 1), Post(1)), null);
        Check(discussion.Rows[0].Post.Id == 1 && discussion.Rows[1].Depth == 1 && discussion.Rows.All(r => !r.CanRemove),
            "Отображение ответа выше комментария.");
        Console.WriteLine("PASS Ветки комментариев, вложенные ответы, пагинация и удаление.");
    }
}
