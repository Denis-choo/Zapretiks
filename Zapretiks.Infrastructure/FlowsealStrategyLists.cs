using System.Text.RegularExpressions;

namespace Zapretiks.Infrastructure;

internal enum ListKind { Domains, DomainExclusions, Networks, NetworkExclusions }
internal readonly record struct ListReference(ListKind Kind, string FileName);

internal static partial class FlowsealStrategyLists
{
    // Flowseal splits rules with --new and shares filters with --template/--import.
    // Read literal list arguments. A BAT can compute other arguments at runtime.
    public static IReadOnlyList<HashSet<ListReference>> Read(string? script, IReadOnlySet<string> knownFiles)
    {
        var rules = new List<HashSet<ListReference>>();
        if (script is null)
            return rules;

        var templates = new Dictionary<string, HashSet<ListReference>>(StringComparer.Ordinal);
        HashSet<ListReference> lists = [];
        string? template = null;
        var skip = false;

        void FinishRule()
        {
            if (!skip && template is not null)
                templates.TryAdd(template, lists);
            else if (!skip && lists.Count > 0)
                rules.Add(lists);
            lists = [];
            template = null;
            skip = false;
        }

        foreach (var line in script.Split('\n'))
        {
            var text = line.TrimStart().TrimStart('@').TrimStart();
            if (text.StartsWith("::", StringComparison.Ordinal) ||
                text.Equals("rem", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("rem\t", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (Match token in Argument().Matches(text))
            {
                var name = token.Groups["name"].Value.ToLowerInvariant();
                var value = token.Groups["value"].Value;
                switch (name)
                {
                    case "new":
                        FinishRule();
                        break;
                    case "skip":
                        skip = true;
                        break;
                    case "template":
                        template = value;
                        break;
                    case "import":
                        if (templates.TryGetValue(value, out var inherited))
                            lists.UnionWith(inherited);
                        break;
                    default:
                        if (ReadList(name, value, knownFiles) is { } reference)
                            lists.Add(reference);
                        break;
                }
            }
        }
        FinishRule();
        return rules;
    }

    private static ListReference? ReadList(string option, string value, IReadOnlySet<string> knownFiles)
    {
        ListKind? kind = option switch
        {
            "hostlist" => ListKind.Domains,
            "hostlist-exclude" => ListKind.DomainExclusions,
            "ipset" => ListKind.Networks,
            "ipset-exclude" => ListKind.NetworkExclusions,
            _ => null
        };
        if (kind is null)
            return null;

        var path = value.Replace('\\', '/');
        var match = ListPath().Match(path);
        if (!match.Success)
            return null;
        var file = match.Groups["file"].Value.ToLowerInvariant();
        return knownFiles.Contains(file) ? new ListReference(kind.Value, file) : null;
    }

    [GeneratedRegex("""(?<!\S)--(?<name>[a-z][a-z0-9-]*)(?:=(?:"(?<value>[^"]*)"|(?<value>[^\s^]+)))?(?=\s|\^|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Argument();

    [GeneratedRegex("""^(?:%LISTS%/?|%~dp0lists/|\.\./lists/|\./lists/|lists/)(?<file>[a-z0-9-]+\.txt)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListPath();
}
