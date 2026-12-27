using System.IO;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static partial class Program
{
    private static async Task CheckSolutionEditorAsync(string temp)
    {
        var draft = new ProfileEditorViewModel { Name = "Вход в игру", CategoryLabel = "Игры" };
        string[] strategies = ["general.bat", "general (ALT).bat"];
        var ports = "Game Filter (UDP 1024-65535)" + Environment.NewLine + "IPSet (по списку)";
        draft.Configure(strategies, strategies[1], ports, null);
        draft.Include.Text = "https://PLAY.example.test/login?q=secret#top\n192.0.2.145/24";
        var file = Path.Combine(temp, "hosts.txt");
        await File.WriteAllTextAsync(file, "# комментарий\n127.0.0.1 play.example.test chat.example.test\n" +
            "192.0.2.0/24,2001:db8::12/64\n// комментарий\nПример.рф\n");
        await draft.Include.AppendFileAsync(file);
        draft.Exclude.Text = "assets.example.test;198.51.100.1, https://other.example.test/media";
        draft.CompatibilityNotes = "Проверено в лобби\nGame Filter — TCP 443\nIPSet — выключен";
        Execute(draft.UseFiltersCommand);
        Execute(draft.UseFiltersCommand);
        Execute(draft.UseStrategyCommand);
        var profile = draft.Validate();
        Check(profile.IncludeDomains.Length == 3 && profile.IncludeDomains.Contains("play.example.test") &&
            profile.IncludeDomains.Contains("xn--e1afmkfd.xn--p1ai") && profile.ExcludeDomains.Length == 2 &&
            profile.IncludeNetworks.SequenceEqual(["192.0.2.0/24", "2001:db8::/64"]) &&
            profile.ExcludeNetworks.SequenceEqual(["198.51.100.1"]) && draft.ConvertedUrlCount == 2 &&
            !draft.Contents.Contains("secret") && !draft.Contents.Contains("127.0.0.1"), "Неверно разобраны смешанные списки.");
        Check(profile.CompatibleStrategies.SequenceEqual([strategies[1]]) && draft.Strategies[1].Selected &&
            profile.CompatibilityNotes == "Проверено в лобби" + Environment.NewLine + ports,
            "Стратегия или рекомендации не сохранились.");
        draft.Strategies[0].Selected = true;
        Check(draft.Validate().CompatibleStrategies.Length == 2, "Нельзя выбрать несколько стратегий.");
        Execute(draft.ClearStrategiesCommand);
        Check(draft.Validate().CompatibleStrategies.Length == 0, "Не сброшено ограничение по стратегии.");
        Execute(draft.Include.CleanCommand);
        Check(!draft.Include.Text.Contains("https://") && draft.Validate().IncludeDomains.Length == 3, "Очистка адресов.");
        var reopened = new ProfileEditorViewModel(profile);
        Check(reopened.Validate().ExcludeNetworks.SequenceEqual(profile.ExcludeNetworks) &&
            reopened.Validate().IncludeNetworks.SequenceEqual(profile.IncludeNetworks), "Потеря IP при редактировании.");
        reopened.Exclude.Text = "example.test";
        Check(reopened.Conflict is not null, "Нет предупреждения об исключении родительского домена.");
        reopened.Include.Text = "# заголовок\n\nbad-address";
        Check(reopened.Include.Error?.Contains("3") == true, "Потерян номер ошибочной строки.");
        try { reopened.Validate(); throw new Exception("Сохранён неверный адрес."); }
        catch (InvalidDataException) { }
        var ownCopy = new ProfileEditorViewModel(profile, copy: true).Validate();
        var community = profile with { Source = CommunityPublication.Source };
        var personal = new ProfileEditorViewModel(community, copy: true).Validate();
        Check(ownCopy.Id != profile.Id && personal.Id != profile.Id &&
            personal.Source != ProfileEditorViewModel.LocalSource && ProfileEditorViewModel.CanEdit(personal),
            "Личная копия должна иметь собственный идентификатор и сохранять чужое авторство.");
        Console.WriteLine("PASS Редактор, импорт TXT, проверка адресов, стратегии, рекомендации и личные копии.");
    }
}
