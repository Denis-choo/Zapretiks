using System.Text;
using System.Text.RegularExpressions;

namespace Zapretiks.Core;

public static partial class CatalogSearch
{
    // Match terms against an entire publication. The author never has to fit all spellings into its title.
    private static readonly Dictionary<string,string> Aliases = new(StringComparer.Ordinal)
    {
        ["батлфилд"]="battlefield", ["баттлфилд"]="battlefield", ["батла"]="battlefield", ["бф"]="battlefield",
        ["bf"]="battlefield", ["еа"]="ea", ["еаапп"]="ea", ["эпик"]="epic", ["юбисофт"]="ubisoft",
        ["юби"]="ubisoft", ["фолл"]="fall", ["фол"]="fall", ["гайс"]="guys", ["гайз"]="guys", ["твич"]="twitch",
        ["твиче"]="twitch", ["дискорд"]="discord", ["дискорде"]="discord", ["ютуб"]="youtube", ["стим"]="steam",
        ["рокстар"]="rockstar", ["лаунчера"]="лаунчер", ["войти"]="вход", ["логин"]="вход", ["зайти"]="вход",
        ["авторизация"]="вход", ["авторизации"]="вход", ["подвисает"]="завис", ["зависает"]="завис",
        ["фризит"]="завис", ["стрим"]="трансляц", ["стримы"]="трансляц"
    };

    [GeneratedRegex(@"[\p{L}\d]+")]
    private static partial Regex Words();
    private static IEnumerable<string> Tokens(string text) => Words().Matches(text.ToLowerInvariant().Replace('ё','е'))
        .Select(match => Aliases.GetValueOrDefault(match.Value, match.Value));

    public static bool Matches(SolutionProfile p, string author, string search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        var fields = string.Join(' ', p.Name, p.Description, p.CompatibilityNotes, author);
        var addresses = p.IncludeDomains.Concat(p.ExcludeDomains).Concat(p.IncludeNetworks).Concat(p.ExcludeNetworks);
        if (fields.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            addresses.Any(a => a.Contains(search, StringComparison.OrdinalIgnoreCase))) return true;
        var terms = Tokens(search).Where(t => t is not ("не" or "в" or "на" or "для" or "с" or "запускается" or "работает")).ToArray();
        if (terms.Length == 0) return false;
        var words = Tokens(fields).ToHashSet(StringComparer.Ordinal);
        return terms.All(t => words.Any(w => w.StartsWith(t, StringComparison.Ordinal)) ||
            addresses.Any(a => a.Contains(t, StringComparison.OrdinalIgnoreCase)));
    }
}
