using System.Text;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static class ConfigurationEditorTests
{
    private const string Strategy = "general.bat";
    private const string Hosts = "list-general-user.txt";
    private const string Excluded = "list-exclude-user.txt";
    private const string IpSet = "ipset-all.txt";
    private const string ExcludedIp = "ipset-exclude-user.txt";

    public static async Task FilterSettings()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-filters-").ToCleanup();
        var installation = await new BundledFlowseal(temp.Path, new FlowsealInspector()).PrepareAsync();
        var filters = new FlowsealFilters(temp.Path);
        var lists = new FlowsealConfigurationEditor(temp.Path);
        var file = Path.Combine(installation.Directory, "lists", IpSet);
        var flag = Path.Combine(installation.Directory, "utils", "game_filter.enabled");
        var backup = File.ReadAllBytes(file + ".backup");
        var start = await filters.ReadAsync(installation);
        Check(start.SupportsGame && start.SupportsIpSet && start.CanRestoreList && start.IpSet == IpSetMode.Disabled,
            "The bundled installation starts with IPSet none and a restorable list.");
        foreach (var bad in new[] { "", "-1", "0", "65536", "9000-100", "100,,200", "1-2-3", "123&echo", "3\nmode=all" })
        {
            try { await filters.SaveAsync(installation, start, new(GameFilterMode.Tcp, bad), IpSetMode.List); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Accepted malformed port range.");
        }
        Check(start == await filters.ReadAsync(installation), "A failed validation changed the filters.");
        var saved = await filters.SaveAsync(installation, start, new(GameFilterMode.Both, "443, 80, 80", "123,3074-4000,4000-4010"), IpSetMode.List);
        Check(saved.Game == new GameFilter(GameFilterMode.Both, "80,443", "123,3074-4010") &&
            File.ReadAllText(flag) == "mode=all\r\ntcp=80,443\r\nudp=123,3074-4010\r\n" &&
            File.ReadAllBytes(file).SequenceEqual(backup), "Game Filter port ranges or the original list were lost.");
        await ExpectStale(() => filters.SaveAsync(installation, start, start.Game, IpSetMode.Any));
        File.AppendAllText(file, "198.51.100.42/32\r\n");
        var custom = File.ReadAllBytes(file);
        await ExpectStale(() => filters.SaveAsync(installation, saved, saved.Game, IpSetMode.Any));
        var all = await filters.SaveAsync(installation, await filters.ReadAsync(installation), saved.Game with { Mode = GameFilterMode.Udp }, IpSetMode.Any);
        Check(all.IpSet == IpSetMode.Any && new FileInfo(file).Length == 0 &&
            File.ReadAllBytes(file + ".backup").SequenceEqual(custom), "IPSet any or a manual address was lost.");
        var plan = await lists.CreateAsync(installation, Strategy, []);
        Check(plan.CanUndo, "Changing both IPSet files must be recoverable.");
        await lists.UndoAsync(installation, plan);
        Check(File.ReadAllBytes(file).SequenceEqual(custom) && File.ReadAllBytes(file + ".backup").SequenceEqual(backup),
            "Undo did not restore both lists.");
        var off = await filters.SaveAsync(installation, await filters.ReadAsync(installation), new(GameFilterMode.Disabled), IpSetMode.Disabled);
        Check(off.IpSet == IpSetMode.Disabled && File.ReadAllText(file).Trim()=="203.0.113.113/32", "Invalid none marker.");
        var selected = new[] { Solution("only", [], networks: ["192.0.2.45"]) };
        await lists.ApplyAsync(installation, Strategy, selected, await lists.CreateAsync(installation, Strategy, selected));
        var only = await filters.ReadAsync(installation);
        Check(only.IpSet == IpSetMode.Solutions && only.SolutionIps == 1, "Managed-only list is not the full stock list.");
        var restored = await filters.SaveAsync(installation, only, new(GameFilterMode.Tcp), IpSetMode.List);
        Check(File.ReadAllText(file).Contains("192.0.2.45") && restored.IpSet == IpSetMode.List,
            "Restoring IPSet discarded the active solution.");
        var scoped = await filters.SaveAsync(installation, restored, restored.Game, IpSetMode.Solutions);
        Check(scoped.IpSet == IpSetMode.Solutions && File.ReadAllText(file).Contains("192.0.2.45") &&
            !File.ReadAllText(file).Contains("198.51.100.42") && File.ReadAllBytes(file + ".backup").SequenceEqual(custom),
            "IPSet scoped to solutions must preserve the original list.");
        await filters.SaveAsync(installation, scoped, scoped.Game, IpSetMode.List);
        await lists.ApplyAsync(installation, Strategy, [], await lists.CreateAsync(installation, Strategy, []));
        Check(File.ReadAllBytes(file).SequenceEqual(custom), "Removing solution IPs damaged the user's list.");
        File.Delete(file + ".backup");
        File.WriteAllBytes(file, []);
        var missing = await filters.ReadAsync(installation);
        await ExpectStale(() => filters.SaveAsync(installation, missing, start.Game, IpSetMode.List));
        Check(missing == await filters.ReadAsync(installation), "Missing backup should block both changes.");
        File.WriteAllText(file + ".backup", "192.0.2.15\nnot-an-address\n");
        var damaged = await filters.ReadAsync(installation);
        try
        {
            await filters.SaveAsync(installation, damaged, start.Game, IpSetMode.List);
            throw new Exception("A damaged backup was activated.");
        }
        catch (InvalidDataException) { }
        Check(damaged == await filters.ReadAsync(installation), "A damaged backup changed the active filters.");
    }

    public static async Task ApplyAndUndo()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-apply-").ToCleanup();
        var (installation, editor) = Setup(temp.Path);
        var hosts = Path.Combine(temp.Path, "lists", Hosts);
        var excluded = Path.Combine(temp.Path, "lists", Excluded);
        // Arbitrary bytes in a manual comment, mixed newlines and no final newline.
        byte[] manual = [0xef, 0xbb, 0xbf, (byte)'#', 0xfa, .. Encoding.ASCII.GetBytes("\r\nmanual.test")];
        File.WriteAllBytes(hosts, manual);
        var first = Solution("one", ["shared.test", "manual.test", "one.test"], ["skip.test"]);
        var second = Solution("two", ["shared.test"]);
        var selected = new[] { first, second };
        var initial = await editor.CreateAsync(installation, Strategy, selected);
        Check(initial.CanApply && !initial.CanUndo && !File.Exists(excluded), "Preview must be read-only.");
        Check(initial.Files.Single(f => f.FileName == Hosts).Additions.SequenceEqual(["one.test", "shared.test"]), "Manual duplicates.");
        await editor.ApplyAsync(installation, Strategy, selected, initial);
        var installedBytes = File.ReadAllBytes(hosts);
        Check(installedBytes.AsSpan().StartsWith(manual.AsSpan(0, 3)), "BOM must remain first.");
        editor = new(Path.Combine(temp.Path, "data"));
        var current = await editor.CreateAsync(installation, Strategy, selected);
        Check(!current.CanApply && current.CanUndo, "Installed solutions must be idempotent after restart.");
        await editor.UndoAsync(installation, current);
        Check(File.ReadAllBytes(hosts).SequenceEqual(manual) && !File.Exists(excluded), "Undo restores original bytes and absence.");

        await editor.ApplyAsync(installation, Strategy, selected, await editor.CreateAsync(installation, Strategy, selected));
        const string extra = "\r\nhand-edited.test";
        File.AppendAllText(hosts, extra);
        var smaller = await editor.CreateAsync(installation, Strategy, [second]);
        Check(!smaller.CanUndo && smaller.Files.Single(f => f.FileName == Hosts).Removals.SequenceEqual(["one.test"]),
            "A shared entry is retained and an external edit disables snapshot undo.");
        await editor.ApplyAsync(installation, Strategy, [second], smaller);
        Check(!File.Exists(excluded), "Uninstalling the sole owner restores a missing list.");
        var empty = await editor.CreateAsync(installation, Strategy, []);
        Check(empty.CanApply && empty.Files.Single(f => f.FileName == Hosts).Removals.SequenceEqual(["shared.test"]), "Final removal.");
        await editor.ApplyAsync(installation, Strategy, [], empty);
        Check(File.ReadAllBytes(hosts).SequenceEqual(manual.Concat(Encoding.ASCII.GetBytes(extra))),
            "Removing every solution preserves manual bytes and later manual edits.");
    }

    public static async Task StackBundledSolutions()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-stacking-").ToCleanup();
        var bundled = new BundledFlowseal(temp.Path, new FlowsealInspector());
        var installation = await bundled.PrepareAsync();
        var editor = new FlowsealConfigurationEditor(Path.Combine(temp.Path, "editor"));
        string ListPath(string name) => Path.Combine(installation.Directory, "lists", name);
        var originalIpSet = File.ReadAllBytes(ListPath(IpSet));
        var originalIpBackup = File.ReadAllBytes(ListPath(IpSet + ".backup"));
        const string stockHosts = "already.test\n^exact.test\n";
        const string stockExclusions = "blocked.test\n^only.test\n";
        File.WriteAllText(ListPath("list-general.txt"), stockHosts);
        File.WriteAllText(ListPath("list-exclude.txt"), stockExclusions);

        var first = Solution("first", ["SHARED.test.", "a.test", "ALREADY.test.", "under.blocked.test", "only.test",
                "sub.only.test", "exact.test", "collision.shared-exclusion.test"], ["shared-exclusion.test"],
            ["192.0.2.7/32", "198.51.100.33/24", "2001:DB8::9/128"], ["198.51.100.0/25", "2001:db8:1::/48"]);
        var second = Solution("second", ["shared.test", "b.test"], ["shared-exclusion.test"],
            ["192.0.2.7", "192.0.2.9", "2001:db8:1:1::/64"], ["198.51.100.128/25", "2001:db8:1::/48"]);
        var selected = new[] { first, second };
        foreach (var strategy in installation.Strategies)
        {
            var plan = await editor.CreateAsync(installation, strategy.FileName, selected);
            Check(plan.CanApply && plan.Files.Single(f => f.FileName == Hosts).Additions.SequenceEqual(
                ["a.test", "b.test", "exact.test", "only.test", "shared.test"]),
                $"{strategy.FileName} must respect stock lists and merge domains.");
            Check(plan.CoveredCount >= 2 && plan.BlockedSolutions.Contains("first"),
                "Parent host and stock coverage are counted and shadowed solutions are reported.");
            Check(plan.Files.Single(f => f.FileName == Excluded).Additions.SequenceEqual(["shared-exclusion.test"]),
                $"{strategy.FileName} must merge host exclusions.");
            Check(plan.Files.Single(f => f.FileName == IpSet).Additions.SequenceEqual(["192.0.2.7", "192.0.2.9", "2001:db8::9"]),
                $"{strategy.FileName} must merge IPs and drop covered IPv4 and IPv6 networks.");
            Check(plan.Files.Single(f => f.FileName == ExcludedIp).Additions.SequenceEqual(
                ["198.51.100.0/25", "198.51.100.128/25", "2001:db8:1::/48"]), $"{strategy.FileName} must merge IP exclusions.");
            Check(plan.Warnings.Any(w => w.Contains("only.test", StringComparison.Ordinal)) &&
                plan.Warnings.Any(w => w.Contains("список IP будет выключен", StringComparison.Ordinal)),
                $"{strategy.FileName} must explain partial overlap and IPSet mode.");
        }
        Check(File.ReadAllBytes(ListPath(IpSet)).SequenceEqual(originalIpSet), "The preview must leave the bundled marker in place.");
        var reviewed = await editor.CreateAsync(installation, Strategy, selected);
        await editor.ApplyAsync(installation, Strategy, selected, reviewed);
        Check(!File.ReadAllText(ListPath(IpSet)).Contains("203.0.113.113/32", StringComparison.Ordinal) &&
            File.ReadAllLines(ListPath(IpSet)).Contains("2001:db8::9"), "The active list should only contain requested IP entries.");
        var current = await editor.CreateAsync(installation, Strategy, selected);
        Check(current.CanUndo && !current.CanApply, "The installed lists should be stable on the next calculation.");
        await editor.UndoAsync(installation, current);
        Check(File.ReadAllBytes(ListPath(IpSet)).SequenceEqual(originalIpSet), "Undo must restore the IPSet marker.");
        await editor.ApplyAsync(installation, Strategy, selected, await editor.CreateAsync(installation, Strategy, selected));
        await editor.ApplyAsync(installation, Strategy, [second], await editor.CreateAsync(installation, Strategy, [second]));
        Check(File.ReadAllLines(ListPath(Hosts)).Contains("shared.test") && File.ReadAllLines(ListPath(Hosts)).Contains("b.test") &&
            !File.ReadAllLines(ListPath(Hosts)).Contains("a.test") && File.ReadAllLines(ListPath(IpSet)).Contains("192.0.2.7") &&
            File.ReadAllLines(ListPath(Excluded)).Contains("shared-exclusion.test"), "Other solutions must keep their shared entries.");
        await editor.ApplyAsync(installation, Strategy, [], await editor.CreateAsync(installation, Strategy, []));
        Check(File.ReadAllBytes(ListPath(IpSet)).SequenceEqual(originalIpSet) &&
            File.ReadAllBytes(ListPath(IpSet + ".backup")).SequenceEqual(originalIpBackup), "The original mode and backup must survive.");
        Check(File.ReadAllText(ListPath("list-general.txt")) == stockHosts && File.ReadAllText(ListPath("list-exclude.txt")) == stockExclusions,
            "The base lists are read-only.");
    }

    public static async Task StrategyScopes()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-scopes-").ToCleanup();
        var (installation, editor) = Setup(temp.Path);
        var stock = Path.Combine(temp.Path, "lists", "list-general.txt");
        File.WriteAllText(stock, "duplicate.test\n");
        File.WriteAllText(Path.Combine(temp.Path, "lists", "list-exclude.txt"), "partial.test\nbroad.test\n^!api.broad.test\n");
        File.WriteAllText(Path.Combine(temp.Path, Strategy), """
            rem --ipset="%LISTS%ipset-all.txt"
            winws2 --template=h --hostlist-exclude="%LISTS%list-exclude.txt" ^
            --new --template=unused --hostlist-exclude="%LISTS%list-exclude-user.txt" ^
            --new --hostlist="%LISTS%list-general.txt" --hostlist="%LISTS%list-general-user.txt" --import=h ^
            --new --hostlist="%LISTS%list-general-user.txt" --import=h ^
            --new --hostlist="%LISTS%list-general-user.txt"
            """);
        var profile = Solution("scopes", ["duplicate.test", "partial.test", "api.broad.test"], ["not-used.test"], ["192.0.2.7"]);
        var plan = await editor.CreateAsync(installation, Strategy, [profile]);
        Check(plan.Files.Single(f => f.FileName == Hosts).Additions.SequenceEqual(["api.broad.test", "duplicate.test", "partial.test"]) &&
            plan.Files.Single(f => f.FileName == Excluded).Additions.Count == 0 && plan.Files.Single(f => f.FileName == IpSet).Additions.Count == 0,
            "Only active rules count. A match in a subset of rules or a hostlist with exceptions must not drop entries.");
        Check(plan.Warnings.Any(w => w.Contains("api.broad.test", StringComparison.Ordinal) && w.Contains("часть", StringComparison.Ordinal)),
            "Uncertain or partial exclusions should be visible.");
        File.AppendAllText(stock, "# changed after preview\n");
        await ExpectStale(() => editor.ApplyAsync(installation, Strategy, [profile], plan));
        Check(!File.Exists(Path.Combine(temp.Path, "lists", Hosts)), "Changes in read-only lists invalidate the reviewed plan.");
    }

    public static async Task PreserveExternalIpSetEdits()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-ipset-edits-").ToCleanup();
        var (installation, editor) = Setup(temp.Path);
        var file = Path.Combine(temp.Path, "lists", IpSet);
        File.AppendAllText(Path.Combine(temp.Path, Strategy), $" --ipset=\"%LISTS%{IpSet}\"");
        File.WriteAllText(file, "203.0.113.113/32", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var selected = new[] { Solution("first", [], networks: ["192.0.2.7"]) };
        await editor.ApplyAsync(installation, Strategy, selected, await editor.CreateAsync(installation, Strategy, selected));
        File.AppendAllText(file, "# manual comment");
        await editor.ApplyAsync(installation, Strategy, [], await editor.CreateAsync(installation, Strategy, []));
        Check(File.ReadAllLines(file).SequenceEqual(["203.0.113.113/32", "# manual comment"]), "Restore an unterminated marker on its own line.");

        File.WriteAllText(file, "203.0.113.113/32\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await editor.ApplyAsync(installation, Strategy, selected, await editor.CreateAsync(installation, Strategy, selected));
        File.AppendAllText(file, "192.0.2.9\n");
        await editor.ApplyAsync(installation, Strategy, [], await editor.CreateAsync(installation, Strategy, []));
        Check(File.ReadAllText(file) == "192.0.2.9\n", "An address added outside the block keeps IPSet active after removal.");

        await editor.ApplyAsync(installation, Strategy, selected, await editor.CreateAsync(installation, Strategy, selected));
        var removedManualAddress = File.ReadAllText(file).Replace("192.0.2.9\n", "# Removed my address\n", StringComparison.Ordinal);
        File.WriteAllText(file, removedManualAddress);
        Check(!(await editor.CreateAsync(installation, Strategy, selected)).CanApply, "Removing manual addresses keeps selected IPs targeted.");
        await editor.ApplyAsync(installation, Strategy, [], await editor.CreateAsync(installation, Strategy, []));
        Check(File.ReadAllLines(file).SequenceEqual(["203.0.113.113/32", "# Removed my address"]),
            "Removing all addresses after a manual edit must not enable IPSet any.");
    }

    public static async Task ConflictsAndRecovery()
    {
        using var temp = Directory.CreateTempSubdirectory("zapretiks-recovery-").ToCleanup();
        var (installation, editor) = Setup(temp.Path);
        var hosts = Path.Combine(temp.Path, "lists", Hosts);
        var excluded = Path.Combine(temp.Path, "lists", Excluded);
        var profiles = new[] { Solution("one", ["one.test"], ["skip.test"]) };
        var old = await editor.CreateAsync(installation, Strategy, profiles);
        File.WriteAllText(hosts, "# new comment\n");
        await ExpectStale(() => editor.ApplyAsync(installation, Strategy, profiles, old));
        Check(!File.Exists(excluded), "A stale preview must not write any target.");
        var changed = await editor.CreateAsync(installation, Strategy, profiles);
        File.AppendAllText(Path.Combine(temp.Path, Strategy), "\nrem edited");
        await ExpectStale(() => editor.ApplyAsync(installation, Strategy, profiles, changed));
        var current = await editor.CreateAsync(installation, Strategy, profiles);
        var invalid = await editor.CreateAsync(installation, "../general.bat", profiles);
        Check(!invalid.CanApply, "Unapproved strategies cannot write.");
        await editor.ApplyAsync(installation, Strategy, profiles, current);

        // Simulate power loss after the first target was written but before commit.
        var last = Directory.EnumerateFiles(Path.Combine(temp.Path, "data"), "last.json", SearchOption.AllDirectories).Single();
        File.Move(last, Path.Combine(Path.GetDirectoryName(last)!, "pending.json"));
        File.Delete(excluded);
        var recovery = await editor.CreateAsync(installation, Strategy, []);
        Check(recovery.CanUndo && !recovery.CanApply, "An interrupted operation must offer recovery.");
        await editor.UndoAsync(installation, recovery);
        Check(File.ReadAllText(hosts) == "# new comment\n" && !File.Exists(excluded), "Recovery respects each file boundary.");

        await editor.ApplyAsync(installation, Strategy, profiles, await editor.CreateAsync(installation, Strategy, profiles));
        var beforeManualChange = await editor.CreateAsync(installation, Strategy, []);
        var edited = File.ReadAllText(hosts).Replace("one.test", "manual.test", StringComparison.Ordinal);
        File.WriteAllText(hosts, edited);
        await ExpectStale(() => editor.UndoAsync(installation, beforeManualChange));
        var damaged = await editor.CreateAsync(installation, Strategy, []);
        Check(!damaged.CanApply && !damaged.CanUndo && File.ReadAllText(hosts) == edited, "Edited ownership blocks are preserved.");
    }

    private static (ZapretInstallation, FlowsealConfigurationEditor) Setup(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "lists"));
        File.WriteAllText(Path.Combine(root, Strategy), $"winws --hostlist=%LISTS%{Hosts} --hostlist-exclude=%LISTS%{Excluded}");
        return (new(root, true, "test", [new(Strategy, "General")], []), new(Path.Combine(root, "data")));
    }

    private static InstalledProfile Solution(string id, string[] includes, string[]? excludes = null,
        string[]? networks = null, string[]? excludedNetworks = null) =>
        new(new() { Id = id, Name = id, Author = "test", Description = "test", Source = "test", Version = "1",
            UpdatedAt = new(2026, 1, 1), Category = ProfileCategory.Services, IncludeDomains = includes,
            ExcludeDomains = excludes ?? [], IncludeNetworks = networks ?? [], ExcludeNetworks = excludedNetworks ?? [] }, true);

    private static async Task ExpectStale(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Expected stale operation to be refused.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
