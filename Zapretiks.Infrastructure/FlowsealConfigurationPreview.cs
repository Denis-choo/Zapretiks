using System.Globalization;
using System.Net;
using System.Numerics;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed class FlowsealConfigurationPreview : IConfigurationPreview
{
    private static readonly ListTarget[] Targets =
    [
        new(new(ListKind.Domains, "list-general-user.txt"), profile => profile.IncludeDomains),
        new(new(ListKind.DomainExclusions, "list-exclude-user.txt"), profile => profile.ExcludeDomains),
        new(new(ListKind.Networks, ManagedList.IpSetName), profile => profile.IncludeNetworks),
        new(new(ListKind.NetworkExclusions, "ipset-exclude-user.txt"), profile => profile.ExcludeNetworks)
    ];

    internal static IReadOnlyList<string> FileNames { get; } = Targets.Select(target => target.Reference.FileName).ToArray();
    internal static IReadOnlyList<string> UpstreamLists { get; } =
        ["list-general.txt", "list-exclude.txt", "list-google.txt", "ipset-exclude.txt"];
    private static readonly HashSet<string> KnownLists = [.. FileNames, .. UpstreamLists];

    internal static IEnumerable<string> ReferencedUpstreamLists(string? strategy) =>
        FlowsealStrategyLists.Read(strategy, KnownLists).SelectMany(rule => rule).Select(reference => reference.FileName)
            .Intersect(UpstreamLists);

    public Task<ConfigurationPlan> CreateAsync(ZapretInstallation? installation, string? strategyFile,
        IEnumerable<InstalledProfile> profiles, CancellationToken cancellationToken = default) =>
        Task.Run(() => BuildPlanAsync(installation, strategyFile, profiles, cancellationToken), cancellationToken);

    internal static async Task<ConfigurationPlan> BuildPlanAsync(ZapretInstallation? installation, string? strategyFile,
        IEnumerable<InstalledProfile> profiles, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? baseline = null, string? checkedStrategy = null)
    {
        if (installation is not { IsValid: true })
            return new([], ["Подключите папку сборки, чтобы сравнить решения со списками."]);

        var warnings = new List<string>();
        var enabled = profiles.Where(item => item.IsEnabled).Select(item => item.Profile).ToArray();
        if (enabled.Any(profile => profile.IsDemo))
            warnings.Add("Набор включает учебные карточки. Их адреса пропущены.");
        var strategy = installation.Strategies.FirstOrDefault(item =>
            StringComparer.OrdinalIgnoreCase.Equals(item.FileName, strategyFile));
        var real = enabled.Where(profile => !profile.IsDemo).Select(ProfileValidation.Normalize).ToArray();
        var compatible = real.Where(profile => profile.CompatibleStrategies.Length == 0 ||
            profile.CompatibleStrategies.Contains(strategy?.FileName, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (compatible.Length < real.Length)
            warnings.Add($"Другая стратегия требуется для решений: {Examples(real.Except(compatible).Select(profile => profile.Name))}.");

        if (baseline is null && strategy is not null && ProfileValidation.IsStrategyFileName(strategy.FileName))
        {
            try
            {
                checkedStrategy = await LocalFile.ReadTextAsync(Path.Combine(installation.Directory, strategy.FileName),
                    256 * 1024, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (LocalFile.IsReadError(error)) { }
        }
        if (checkedStrategy is null)
            return new([], [.. warnings, "Выберите доступную стратегию запуска, чтобы проверить её списки."]);

        var rules = FlowsealStrategyLists.Read(checkedStrategy, KnownLists);
        var texts = baseline ?? await ReadListsAsync(installation.Directory, warnings, cancellationToken).ConfigureAwait(false);
        var sources = new Dictionary<ListReference, ListContents>();
        foreach (var reference in rules.SelectMany(rule => rule).Concat(Targets.Select(target => target.Reference)).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            sources[reference] = ListContents.Parse(texts.GetValueOrDefault(reference.FileName), reference.Kind);
        }

        var requested = new Dictionary<ListReference, string[]>();
        var additions = new Dictionary<ListReference, HashSet<string>>();
        var blockedIds = real.Except(compatible).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var covered = 0;
        var duplicates = 0;
        foreach (var target in Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reference = target.Reference;
            var items = compatible.SelectMany(target.Entries).ToArray();
            var unique = items.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            duplicates += items.Length - unique.Length;
            requested[reference] = unique;
            additions[reference] = [];
            if (unique.Length == 0)
                continue;

            var scopes = rules.Where(rule => rule.Contains(reference)).ToArray();
            void Unsupported()
            {
                foreach (var solution in compatible.Where(p => target.Entries(p).Length > 0))
                    blockedIds.Add(solution.Id);
            }
            if (scopes.Length == 0)
            {
                Unsupported();
                warnings.Add($"Выбранная стратегия не использует {reference.FileName}. Его адреса пропущены.");
                continue;
            }

            var own = sources[reference];
            if (reference.FileName == ManagedList.IpSetName && !MayAddIps(own, warnings))
            {
                if (own.Text is null || own.Count != 0) Unsupported();
                continue;
            }

            // A stock list only makes a user entry redundant when it is present in every rule using that user list.
            var peers = scopes[0].Where(peer => peer.Kind == reference.Kind && scopes.All(rule => rule.Contains(peer)) &&
                (peer == reference || !sources[peer].HasHostExemptions));
            var existing = peers.SelectMany(peer => sources[peer].Entries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Only literal suffix matches count. A hostlist with exceptions or ^exact entries
            // cannot prove that all of a child domain is already covered.
            var fresh = unique.Where(entry => !existing.Contains(entry)).ToArray();
            if (reference.Kind is ListKind.Domains or ListKind.DomainExclusions)
            {
                var known = peers.Where(p => !sources[p].HasHostExemptions)
                    .SelectMany(p => sources[p].Entries).Concat(unique)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                fresh = fresh.Where(domain =>
                {
                    for (int i = domain.IndexOf('.'); i >= 0; i = domain.IndexOf('.', i + 1))
                        if (known.Contains(domain[(i + 1)..])) return false;
                    return true;
                }).ToArray();
            }
            covered += unique.Length - fresh.Length;
            additions[reference].UnionWith(fresh);
        }

        foreach (var target in Targets.Where(target => target.Reference.Kind is ListKind.Domains or ListKind.Networks))
            ExplainConflicts(target, rules, sources, requested[target.Reference], additions, compatible, warnings, blockedIds);

        if (duplicates > 0)
            warnings.Add($"Совпадающие записи выбранных решений объединены ({duplicates}).");
        var ipset = Targets.Single(target => target.Reference.Kind == ListKind.Networks).Reference;
        if (additions[ipset].Count > 0 && ManagedList.IsDisabledIpSet(sources[ipset].Text))
            warnings.Add("В списке IP будут только адреса выбранных решений. После снятия последнего IP-решения список IP будет выключен.");
        if (additions[ipset].Count > 0 && checkedStrategy.Contains("%GameFilter", StringComparison.OrdinalIgnoreCase) &&
            compatible.Any(profile => profile.Category == ProfileCategory.Games && profile.IncludeNetworks.Length > 0))
        {
            try
            {
                var flag = ListTransaction.Read(Path.Combine(installation.Directory, "utils", "game_filter.enabled"), 4096);
                if (GameFilter.Parse(flag).Mode == GameFilterMode.Disabled)
                    warnings.Add("Game Filter выключен. IP из игровых решений действуют только на обычных портах выбранной стратегии.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                warnings.Add("Не удалось прочитать настройки игровых портов. Проверьте Game Filter на «Обзоре».");
            }
        }

        var files = Targets.Select(target =>
        {
            var reference = target.Reference;
            return new ConfigurationFilePlan(reference.FileName, sources[reference].Text is not null,
                sources[reference].Count, additions[reference].Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }).ToArray();
        return new(files, warnings) { BlockedSolutions = [.. blockedIds], CoveredCount = covered };
    }

    private static async Task<Dictionary<string, string?>> ReadListsAsync(string root, List<string> warnings, CancellationToken token)
    {
        var result = new Dictionary<string, string?>();
        foreach (var name in KnownLists)
        {
            try
            {
                result[name] = await LocalFile.ReadTextAsync(Path.Combine(root, "lists", name), ListTransaction.MaxListBytes, token)
                    .ConfigureAwait(false);
            }
            catch (FileNotFoundException) { result[name] = null; }
            catch (Exception error) when (LocalFile.IsReadError(error))
            {
                warnings.Add($"Не удалось прочитать {name}.");
                result[name] = null;
            }
        }
        return result;
    }

    private static bool MayAddIps(ListContents list, List<string> warnings)
    {
        if (list.Text is null)
            warnings.Add("Файл ipset-all.txt отсутствует. Проверьте папку сборки перед добавлением IP.");
        else if (ManagedList.IsDisabledIpSet(list.Text))
            return true;
        else if (list.Count == 0)
            warnings.Add("IPSet уже включён в режиме any. Стратегия проверяет любой IP на своих портах, и отдельно добавлять адреса не требуется.");
        else if (list.Entries.Contains(ManagedList.DisabledIp) ||
            list.Text.Contains(ManagedList.DisabledIp + "/32", StringComparison.Ordinal) || list.Entries.Count == 0)
            warnings.Add("В IPSet смешаны режимы или содержимое не распознано. Пользовательские IP пока пропущены.");
        else
            return true;
        return false;
    }

    private static void ExplainConflicts(ListTarget target, IReadOnlyList<HashSet<ListReference>> rules,
        IReadOnlyDictionary<ListReference, ListContents> sources, string[] requested,
        Dictionary<ListReference, HashSet<string>> additions, SolutionProfile[] profiles, List<string> warnings, HashSet<string> blockedIds)
    {
        if (requested.Length == 0)
            return;

        bool domains = target.Reference.Kind == ListKind.Domains;
        var opposite = domains ? ListKind.DomainExclusions : ListKind.NetworkExclusions;
        var coverages = rules.Where(rule => rule.Contains(target.Reference)).Select(rule =>
        {
            var excluded = rule.Where(reference => reference.Kind == opposite).ToArray();
            IEnumerable<string> Entries(ListReference reference) => sources[reference].Entries.Concat(
                additions.TryGetValue(reference, out var extra) ? extra : Enumerable.Empty<string>());
            return domains
                ? Coverage.Domains(excluded.Where(reference => !sources[reference].HasHostExemptions).SelectMany(Entries),
                    excluded.Where(reference => sources[reference].HasHostExemptions).SelectMany(Entries))
                : Coverage.Networks(excluded.SelectMany(Entries));
        }).ToArray();
        if (coverages.Length == 0)
            return;

        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partial = new List<string>();
        foreach (var address in requested)
        {
            if (coverages.All(rule => rule.Covers(address)))
                blocked.Add(address);
            else if (coverages.Any(rule => rule.Intersects(address)))
                partial.Add(address);
        }
        if (blocked.Count > 0)
        {
            additions[target.Reference].ExceptWith(blocked);
            var shadowed = profiles.Where(p => target.Entries(p).Any(blocked.Contains)).ToArray();
            foreach (var profile in shadowed) blockedIds.Add(profile.Id);
            var affected = shadowed.Select(p => $"«{p.Name}»");
            var responsible = profiles.Where(p => {
                var scope = domains ? Coverage.Domains(p.ExcludeDomains, []) : Coverage.Networks(p.ExcludeNetworks);
                return blocked.Any(scope.Covers);
            }).Select(p => $"«{p.Name}»").ToArray();
            if (responsible.Length > 0)
                warnings.Add($"Проверьте исключения в {Examples(responsible)}.");
            warnings.Add($"В решениях {Examples(affected)} исключения перекрывают адреса {Examples(blocked)}. Эти записи пропущены.");
        }
        if (partial.Count > 0)
            warnings.Add($"Для {Examples(partial)} исключения могут действовать на часть адресов или правил стратегии.");
    }

    private static string Examples(IEnumerable<string> values)
    {
        var items = values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var excerpt = string.Join(", ", items.Take(4));
        return items.Length > 4 ? $"{excerpt} и ещё {items.Length - 4}" : excerpt;
    }

    private sealed record ListTarget(ListReference Reference, Func<SolutionProfile, string[]> Entries);

    private sealed record ListContents(string? Text, int Count, HashSet<string> Entries, bool HasHostExemptions)
    {
        public static ListContents Parse(string? text, ListKind kind)
        {
            var lines = (text ?? "").TrimStart('\uFEFF')
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line[0] is not ('#' or ';' or '/')).ToArray();
            var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasHostExemptions = false;
            foreach (var line in lines)
            {
                var separator = line.AsSpan().IndexOfAny(' ', '\t');
                var token = separator < 0 ? line : line[..separator];
                if (kind is ListKind.Networks or ListKind.NetworkExclusions)
                {
                    if (ProfileValidation.NormalizeNetwork(token) is { } network)
                        entries.Add(network);
                    continue;
                }

                var domain = token.TrimStart('^', '!');
                var flags = token.AsSpan(0, token.Length - domain.Length);
                if (flags.Contains('!'))
                    hasHostExemptions = true;
                else if (domain.Length is > 0 and <= 253 && domain[0] != '.' && domain[^1] != '.' &&
                    domain.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
                    entries.Add(flags.Contains('^') ? "^" + domain : domain);
            }
            return new(text, lines.Length, entries, hasHostExemptions);
        }
    }

    private sealed record Coverage(Func<string, bool> Covers, Func<string, bool> Intersects)
    {
        public static Coverage Domains(IEnumerable<string> entries, IEnumerable<string> possibleEntries)
        {
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var suffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var name = entry.TrimStart('^');
                if (!entry.StartsWith('^'))
                    suffixes.Add(name);
                ancestors.UnionWith(DomainAndParents(name));
            }
            // A manual ! entry can override a broader match within that same file.
            var possibleSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in possibleEntries)
            {
                var name = entry.TrimStart('^');
                if (!entry.StartsWith('^'))
                    possibleSuffixes.Add(name);
                ancestors.UnionWith(DomainAndParents(name));
            }

            bool Covers(string name) => DomainAndParents(name).Any(suffixes.Contains);
            return new(Covers, name => Covers(name) || ancestors.Contains(name) || DomainAndParents(name).Any(possibleSuffixes.Contains));
        }

        public static Coverage Networks(IEnumerable<string> entries)
        {
            var ranges = new List<NetworkRange>();
            foreach (var next in entries.Select(NetworkRange.Parse).OrderBy(range => range.Bits).ThenBy(range => range.Start))
            {
                if (ranges.Count > 0 && ranges[^1].Bits == next.Bits && next.Start <= ranges[^1].End + 1)
                    ranges[^1] = ranges[^1] with { End = BigInteger.Max(ranges[^1].End, next.End) };
                else
                    ranges.Add(next);
            }

            bool Matches(string address, bool whole)
            {
                var candidate = NetworkRange.Parse(address);
                int first = 0, last = ranges.Count;
                while (first < last)
                {
                    var middle = first + (last - first) / 2;
                    var range = ranges[middle];
                    if (range.Bits < candidate.Bits || range.Bits == candidate.Bits && range.End < candidate.Start)
                        first = middle + 1;
                    else
                        last = middle;
                }
                if (first == ranges.Count || ranges[first].Bits != candidate.Bits)
                    return false;
                var overlap = ranges[first];
                return whole ? overlap.Start <= candidate.Start && overlap.End >= candidate.End : overlap.Start <= candidate.End;
            }

            return new(address => Matches(address, true), address => Matches(address, false));
        }

        private static IEnumerable<string> DomainAndParents(string name)
        {
            yield return name;
            for (var index = name.IndexOf('.'); index >= 0; index = name.IndexOf('.', index + 1))
                yield return name[(index + 1)..];
        }
    }

    private readonly record struct NetworkRange(int Bits, BigInteger Start, BigInteger End)
    {
        public static NetworkRange Parse(string normalized)
        {
            var parts = normalized.Split('/');
            var bytes = IPAddress.Parse(parts[0]).GetAddressBytes();
            var bits = bytes.Length * 8;
            var prefix = parts.Length == 1 ? bits : int.Parse(parts[1], CultureInfo.InvariantCulture);
            var start = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            return new(bits, start, start + (BigInteger.One << (bits - prefix)) - BigInteger.One);
        }
    }
}
