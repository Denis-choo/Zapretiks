namespace Zapretiks.App.ViewModels;

internal static class ListChangeText
{
    public static string Summary(int added, int removed)
    {
        if (added == 0 && removed == 0) return "Изменений в списках нет";
        if (added == 0) return $"{Verb(removed, "Удалится", "Удалятся")} {Records(removed)}";
        if (removed == 0) return $"{Verb(added, "Добавится", "Добавятся")} {Records(added)}";
        return $"{Verb(added, "Добавится", "Добавятся")} {Records(added)}, {Verb(removed, "удалится", "удалятся")} {removed}";
    }

    private static string Verb(int count, string one, string many) =>
        count % 10 == 1 && count % 100 != 11 ? one : many;

    private static string Records(int n) =>
        $"{n} " + ((n % 100) is >= 11 and <= 14 ? "записей" :
            (n % 10) switch { 1 => "запись", 2 or 3 or 4 => "записи", _ => "записей" });
}
