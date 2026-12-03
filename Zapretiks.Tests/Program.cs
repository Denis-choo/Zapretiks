using Zapretiks.Core;
using Zapretiks.Infrastructure;

if (args is ["--runtime-test-engine", ..])
{
    if (args is [_, "--probe-console"])
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "console.txt"),
            RuntimeControlTests.HasConsoleWindow() ? "console" : "background");
    await Task.Delay(TimeSpan.FromMinutes(1));
    return 0;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("Canonical domain and network validation", ValidateEntries),
    ("Embedded catalog labels demos and validates links to user reports", LoadCatalog),
    ("Local state survives a fresh store instance", PersistState),
    ("Duplicate IDs leave the last saved state readable", RejectDuplicates),
    ("Profile exchange validates the schema and clears verification", TransferProfile),
    ("Cover images are portable and reject remote references and oversized rasters", TransferCover),
    ("Flowseal folder validation and strategy discovery", InspectInstallation),
    ("Embedded Flowseal 2 starts with all its strategies and preserves editable files", PrepareBundledFlowseal),
    ("Preview skips duplicates, conflicts, and demo entries without writing", PreviewChanges),
    ("Disabled IPSet keeps its mode marker", PreserveIpsetMode),
    ("Steam scanner reads an additional library and ignores partial installs", ScanSteamLibraries),
    ("Runtime state is scoped to the connected executable path", RuntimeStatusTests.ScopedPaths),
    ("Runtime state distinguishes unavailable, missing, and unreadable processes", RuntimeStatusTests.UnknownStates),
    ("Runtime state supports cancellation without leaking process details", RuntimeStatusTests.Cancellation),
    ("Managed strategies start, switch, and stop the owned Windows process", RuntimeControlTests.Lifecycle),
    ("Zapret 2 launches without a console from a minimized Flowseal strategy", RuntimeControlTests.BackgroundZapret2),
    ("A failed switch attempts to restore the previous strategy", RuntimeControlTests.FailedSwitch),
    ("Solutions apply and undo their own changes", ConfigurationEditorTests.ApplyAndUndo),
    ("An outdated or interrupted write preserves user changes", ConfigurationEditorTests.ConflictsAndRecovery)
};

static async Task PrepareBundledFlowseal()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-flowseal-").ToCleanup();
    var bundled = new BundledFlowseal(directory.Path, new FlowsealInspector());
    var installations = await Task.WhenAll(bundled.PrepareAsync(), bundled.PrepareAsync());
    var installation = installations[0];
    Check(installations.All(item => item.IsValid && item.Version == BundledFlowseal.Version &&
        item.EngineFileName == "winws2.exe" && item.Strategies.Count == 24 &&
        item.Strategies[0].FileName == "general.bat"), "Expected the fully embedded Flowseal 2.0.0 release.");
    var editedList = Path.Combine(installation.Directory, "lists", "list-general-user.txt");
    await File.WriteAllTextAsync(editedList, "example.test");
    var lua = Path.Combine(installation.Directory, "lua", "blobs.lua");
    File.Delete(lua);
    Check((await bundled.PrepareAsync()).IsValid && File.Exists(lua) &&
        await File.ReadAllTextAsync(editedList) == "example.test",
        "Preparing the embedded release again must restore missing files and keep library edits.");
}

var failures = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"FAIL {name}{Environment.NewLine}{error}");
        failures++;
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static Task ValidateEntries()
{
    var normalized = ProfileValidation.Normalize(Sample() with
    {
        IncludeDomains = ["PLAY.EXAMPLE.TEST.", "play.example.test"],
        IncludeNetworks = ["192.0.2.40/24", "192.0.2.0/24", "2001:db8::40/64"]
    });
    Check(normalized.IncludeDomains.SequenceEqual(["play.example.test"]), "Domains should be canonical and unique.");
    Check(normalized.IncludeNetworks.SequenceEqual(["192.0.2.0/24", "2001:db8::/64"]), "CIDRs should be canonical and unique.");
    Check(ProfileValidation.NormalizeDomain("https://play.example.test/") is null, "URLs must be rejected.");
    Check(ProfileValidation.NormalizeNetwork("127.1") is null, "Noncanonical IPv4 forms must be rejected.");
    Check(ProfileValidation.NormalizeNetwork("192.0.2.0/33") is null, "Invalid prefixes must be rejected.");
    Check(!ProfileValidation.IsStrategyFileName("../general.bat"), "Strategy paths must be rejected.");
    return Task.CompletedTask;
}

static async Task LoadCatalog()
{
    var profiles = await new EmbeddedCatalogService().LoadAsync();
    Check(profiles.Count >= 4 && profiles.All(item => item.IsDemo && !item.IsVerified), "Seed entries must carry demo provenance.");
    Check(profiles.Select(item => item.Category).Distinct().Count() == 2, "Both demo categories should be represented.");
    var reports = profiles.Where(item => item.ReportUrl is not null).ToArray();
    Check(reports.Length == 6 && reports.All(item => new Uri(item.ReportUrl!).Host == "github.com" &&
        item.IncludeDomains.Length + item.ExcludeDomains.Length + item.IncludeNetworks.Length + item.ExcludeNetworks.Length == 0),
        "User reports must have source links and carry no list changes.");
    var report = reports[0];
    await RejectAsync(() => Task.FromResult(ProfileValidation.Normalize(report with { IsDemo = false })));
    await RejectAsync(() => Task.FromResult(ProfileValidation.Normalize(report with
    {
        ReportUrl = "https://github.com@example.org/owner/repo/issues/1"
    })));
}

static async Task PersistState()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-state-").ToCleanup();
    var store = new JsonUserStore(directory.Path);
    Check((await store.LoadAsync()).Profiles.Length == 0, "New libraries start empty.");
    await store.SaveAsync(new(new UserSettings(directory.Path, "general (ALT).bat", true, AutoScanSteam: true), [new(Sample(), true)]));
    var saved = await new JsonUserStore(directory.Path).LoadAsync();
    Check(saved.Settings.AutoScanSteam && saved.Settings.OnboardingCompleted && saved.Settings.StrategyFile == "general (ALT).bat",
        "Preferences must persist.");
    Check(saved.Profiles.Single().IsEnabled && saved.Profiles.Single().Profile.Id == Sample().Id, "Installed state must persist.");
}

static async Task RejectDuplicates()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-dupes-").ToCleanup();
    var store = new JsonUserStore(directory.Path);
    var state = new UserState(new(), [new(Sample(), false)]);
    await store.SaveAsync(state);
    await RejectAsync(() => store.SaveAsync(state with
    {
        Profiles = [.. state.Profiles, new(Sample() with { Id = Sample().Id.ToUpperInvariant() }, true)]
    }));
    Check((await store.LoadAsync()).Profiles.Length == 1, "Failed saves must preserve the previous state.");
}

static async Task TransferProfile()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-profile-").ToCleanup();
    var path = Path.Combine(directory.Path, "profile.json");
    var transfer = new JsonProfileTransfer();
    await transfer.ExportAsync(path, Sample() with { IsVerified = true });
    var imported = await transfer.ImportAsync(path);
    Check(!imported.IsVerified && imported.Source == "Локальный импорт", "Imported profiles cannot claim local verification.");
    var valid = await File.ReadAllTextAsync(path);
    await File.WriteAllTextAsync(path, valid.Insert(1, "\"command\":\"example.exe\","));
    await RejectAsync(() => transfer.ImportAsync(path));
    await File.WriteAllTextAsync(path, valid.Insert(1, "\"id\":\"duplicate\","));
    await RejectAsync(() => transfer.ImportAsync(path));
    await File.WriteAllBytesAsync(path, new byte[JsonProfileTransfer.MaxProfileBytes + 1]);
    await RejectAsync(() => transfer.ImportAsync(path));
}

static async Task TransferCover()
{
    const string cover = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9vkAAAAASUVORK5CYII=";
    using var directory = Directory.CreateTempSubdirectory("zapretiks-cover-").ToCleanup();
    var path = Path.Combine(directory.Path, "solution.json");
    var transfer = new JsonProfileTransfer();
    await transfer.ExportAsync(path, Sample());
    Check((await transfer.ImportAsync(path)).CoverImage is null, "Covers should remain optional.");
    await transfer.ExportAsync(path, Sample() with { CoverImage = cover });
    Check((await transfer.ImportAsync(path)).CoverImage == cover, "Covers should survive solution JSON export and import.");
    var store = new JsonUserStore(directory.Path);
    await store.SaveAsync(new(new(), [new(Sample() with { CoverImage = cover }, false)]));
    Check((await store.LoadAsync()).Profiles.Single().Profile.CoverImage == cover, "Covers should survive a local restart.");

    var oversized = Convert.FromBase64String(cover);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(16), CoverImageData.MaxSide + 1);
    var document = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
    foreach (var invalid in new[] { "https://example.test/cover.png", Convert.ToBase64String(oversized), "Zg==" })
    {
        document["coverImage"] = invalid;
        await File.WriteAllTextAsync(path, document.ToJsonString());
        await RejectAsync(() => transfer.ImportAsync(path));
    }
}

static async Task InspectInstallation()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-inspect-").ToCleanup();
    var inspector = new FlowsealInspector();
    Check(!(await inspector.InspectAsync(directory.Path)).IsValid, "An empty folder cannot be a valid installation.");
    WriteFixture(directory.Path);
    var installation = await inspector.InspectAsync(directory.Path);
    Check(installation.IsValid && installation.Version == "1.2.3" && installation.HasServiceScript, "Expected fixture version and components.");
    Check(installation.Strategies.Any(item => item.FileName == "general (ALT).bat"), "ALT strategies should be discoverable.");
    Check(installation.Strategies.All(item => item.FileName != "other.bat"), "Unrelated batch files must be ignored.");
}

static async Task PreviewChanges()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-preview-").ToCleanup();
    WriteFixture(directory.Path);
    var list = Path.Combine(directory.Path, "lists", "list-general-user.txt");
    const string original = "# manual\nmanual.example.test\n";
    await File.WriteAllTextAsync(list, original);
    var installation = await new FlowsealInspector().InspectAsync(directory.Path);
    var include = Sample() with { IncludeDomains = ["manual.example.test", "new.example.test", "conflict.example.test"] };
    var exclude = Sample() with { Id = "exclude", ExcludeDomains = ["conflict.example.test"] };
    var demo = Sample() with { Id = "demo", IsDemo = true, IncludeDomains = ["ignored.example.test"] };
    var plan = await new FlowsealConfigurationPreview().CreateAsync(installation, "general.bat",
        [new(include, true), new(exclude, true), new(demo, true), new(Sample(), false)]);
    var additions = plan.Files.Single(item => item.FileName.EndsWith("list-general-user.txt", StringComparison.Ordinal)).Additions;
    Check(additions.SequenceEqual(["new.example.test"]), "The plan must suppress manual, demo, and conflicted includes.");
    Check(plan.Warnings.Count > 0, "The plan must explain conflicts or demo entries.");
    Check(await File.ReadAllTextAsync(list) == original, "Preview must preserve manual data byte for byte.");
}

static async Task PreserveIpsetMode()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-ipset-").ToCleanup();
    WriteFixture(directory.Path);
    var ipset = Path.Combine(directory.Path, "lists", "ipset-all.txt");
    const string marker = "203.0.113.113/32\n";
    await File.WriteAllTextAsync(ipset, marker);
    var installation = await new FlowsealInspector().InspectAsync(directory.Path);
    var plan = await new FlowsealConfigurationPreview().CreateAsync(installation, "general.bat",
        [new(Sample() with { IncludeNetworks = ["192.0.2.0/24"] }, true)]);
    Check(plan.Files.Single(item => item.FileName.EndsWith("ipset-all.txt", StringComparison.Ordinal)).Additions.Count == 0,
        "Adding IP entries must not flip the IPSet mode.");
    Check(await File.ReadAllTextAsync(ipset) == marker, "The IPSet marker must be preserved.");
}

static async Task ScanSteamLibraries()
{
    using var directory = Directory.CreateTempSubdirectory("zapretiks-steam-").ToCleanup();
    var root = Path.Combine(directory.Path, "Steam");
    var secondary = Path.Combine(directory.Path, "Extra library");
    var apps = Directory.CreateDirectory(Path.Combine(root, "steamapps")).FullName;
    var extraApps = Directory.CreateDirectory(Path.Combine(secondary, "steamapps")).FullName;
    var escaped = secondary.Replace("\\", "\\\\", StringComparison.Ordinal);
    await File.WriteAllTextAsync(Path.Combine(apps, "libraryfolders.vdf"),
        $"\"libraryfolders\" {{ \"1\" {{ \"path\" \"{escaped}\" }} }}");
    Directory.CreateDirectory(Path.Combine(extraApps, "common", "Example"));
    await File.WriteAllTextAsync(Path.Combine(extraApps, "appmanifest_42.acf"),
        "\"AppState\" { \"appid\" \"42\" \"name\" \"Example\" \"installdir\" \"Example\" \"StateFlags\" \"4\" }");
    await File.WriteAllTextAsync(Path.Combine(extraApps, "appmanifest_43.acf"),
        "\"AppState\" { \"appid\" \"43\" \"name\" \"Partial\" \"installdir\" \"Example\" \"StateFlags\" \"2\" }");
    var result = await new SteamScanner(root).ScanAsync();
    Check(result.SteamFound && result.Games.Single().AppId == 42, "Only the fully installed game should be detected.");
}

static void WriteFixture(string directory)
{
    var bin = Directory.CreateDirectory(Path.Combine(directory, "bin")).FullName;
    Directory.CreateDirectory(Path.Combine(directory, "lists"));
    foreach (var component in new[] { "winws.exe", "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll" })
        File.WriteAllText(Path.Combine(bin, component), "test fixture, non-executable");
    const string strategy = "--hostlist=\"%LISTS%list-general-user.txt\" --hostlist-exclude=\"%LISTS%list-exclude-user.txt\" "
        + "--ipset=\"%LISTS%ipset-all.txt\" --ipset-exclude=\"%LISTS%ipset-exclude-user.txt\"";
    File.WriteAllText(Path.Combine(directory, "general.bat"), strategy);
    File.WriteAllText(Path.Combine(directory, "general (ALT).bat"), strategy);
    File.WriteAllText(Path.Combine(directory, "other.bat"), "fixture");
    File.WriteAllText(Path.Combine(directory, "service.bat"), "set \"LOCAL_VERSION=1.2.3\"\n");
}

static SolutionProfile Sample() => new()
{
    Id = "example",
    Name = "Example",
    Description = "Example profile for testing",
    Author = "Zapretiks",
    Version = "1.0",
    Source = "Tests",
    Category = ProfileCategory.Games,
    UpdatedAt = new DateOnly(2026, 11, 12)
};

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task RejectAsync(Func<Task> action)
{
    try
    {
        await action();
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new InvalidOperationException("Expected invalid input to be rejected.");
}

internal static class TestDirectories
{
    public static Cleanup ToCleanup(this DirectoryInfo directory) => new(directory.FullName);

    internal sealed record Cleanup(string Path) : IDisposable
    {
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
