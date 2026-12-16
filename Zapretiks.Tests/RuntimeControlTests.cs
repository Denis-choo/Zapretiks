using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

internal static class RuntimeControlTests
{
    public static async Task Lifecycle()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = await Fixture.Create();
        using var control = fixture.NewController();
        var installation = fixture.Installation;
        var started = await control.StartAsync(installation, "general.bat");
        Check(started.Succeeded && control.Current?.StrategyFile == "general.bat", started.Message);
        var rejected = await control.StartAsync(installation, "general (ALT).bat");
        Check(!rejected.Succeeded && control.Current?.StrategyFile == "general.bat", rejected.Message);
        var switched = await control.SwitchAsync(installation, "general (ALT).bat");
        Check(switched.Succeeded && control.Current?.StrategyFile == "general (ALT).bat", switched.Message);

        var originalRun = control.Current!;
        var restarted = await control.RestartAsync(installation, originalRun);
        var restartedRun = control.Current!;
        Check(restarted.Succeeded && restartedRun?.StrategyFile == originalRun.StrategyFile &&
            !ReferenceEquals(originalRun, restartedRun), restarted.Message);
        var staleRestart = await control.RestartAsync(installation, originalRun);
        Check(!staleRestart.Succeeded && ReferenceEquals(restartedRun, control.Current),
            "A restart must apply to the exact run captured by the caller.");

        // An external engine at exactly the same path is still outside the controller's job.
        using var external = Process.Start(new ProcessStartInfo(fixture.Engine, "--runtime-test-engine")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            var blockedRestart = await control.RestartAsync(installation, restartedRun!);
            Check(!blockedRestart.Succeeded && ReferenceEquals(restartedRun, control.Current) && !external.HasExited,
                "A restart must leave both processes alive when the installation has an external engine.");
            var stopped = await control.StopAsync();
            Check(stopped.Succeeded && control.Current is null && !external.HasExited, stopped.Message);
            var externalConflict = await control.StartAsync(installation, "general.bat");
            Check(!externalConflict.Succeeded && control.Current is null && !external.HasExited,
                "The external process must block start and survive it.");
        }
        finally
        {
            if (!external.HasExited) external.Kill();
            await external.WaitForExitAsync();
        }
        var afterStop = await control.StartAsync(installation, "general.bat");
        Check(afterStop.Succeeded, $"Start after stop must succeed. {afterStop.Message}");
        control.Dispose();
        await fixture.AssertNoEngine();
    }

    public static async Task FailedSwitch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = await Fixture.Create();
        using var control = fixture.NewController();
        var installation = fixture.Installation;
        var started = await control.StartAsync(installation, "general.bat");
        Check(started.Succeeded, started.Message);
        var invalid = await control.SwitchAsync(installation, @"..\general.bat");
        Check(!invalid.Succeeded && control.Current?.StrategyFile == "general.bat",
            "An invalid candidate must not interrupt a running strategy.");
        var failure = await control.SwitchAsync(installation, "general (broken).bat");
        Check(!failure.Succeeded && control.Current?.StrategyFile == "general.bat", failure.Message);
        var stopped = await control.StopAsync();
        Check(stopped.Succeeded, stopped.Message);
        await fixture.AssertNoEngine();
    }

    public static async Task StopConfirmedExternal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = await Fixture.Create(zapret2: true);
        using var control = fixture.NewController();
        using var first = LaunchTestEngine();
        using var second = LaunchTestEngine();
        try
        {
            var status = await new FlowsealRuntimeInspector().InspectAsync(fixture.Installation);
            var target = status.IdentifiedProcesses.Single(process => process.ProcessId == first.Id);
            Check(!(await control.StopExternalAsync([target with { CreationTime = target.CreationTime - 1 }])).Succeeded &&
                !first.HasExited, "A stale identity must not stop a process.");
            Check(!(await control.StopExternalAsync([target with { ExecutablePath = fixture.Engine + ".other" }])).Succeeded &&
                !first.HasExited, "The image path must match exactly.");
            var result = await control.StopExternalAsync([target]);
            Check(result.Succeeded && first.HasExited && !second.HasExited, "Only the confirmed process should be stopped.");
        }
        finally
        {
            await End(first);
            await End(second);
        }

        Process LaunchTestEngine() => Process.Start(new ProcessStartInfo(fixture.Engine, "--runtime-test-engine")
        {
            UseShellExecute = false, CreateNoWindow = true
        })!;

        static async Task End(Process process)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
    }

    public static async Task BackgroundZapret2()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = await Fixture.Create(zapret2: true);
        using var control = fixture.NewController();
        var installation = fixture.Installation;
        var report = Path.Combine(installation.Directory, "bin", "console.txt");
        var original = await File.ReadAllTextAsync(Path.Combine(installation.Directory, "general.bat"));
        var start = await control.StartAsync(installation, "general.bat");
        Check(start.Succeeded && installation.EngineFileName == "winws2.exe", start.Message);
        var elapsed = Stopwatch.StartNew();
        while (!File.Exists(report) && elapsed.Elapsed < TimeSpan.FromSeconds(4))
            await Task.Delay(50);
        Check(File.Exists(report), "The test engine did not report its console state.");
        Check(await File.ReadAllTextAsync(report) == "background", "winws2 must run without a console window.");
        var switched = await control.SwitchAsync(installation, "general (ALT).bat");
        Check(switched.Succeeded && control.Current?.StrategyFile == "general (ALT).bat", switched.Message);
        Check((await control.StopAsync()).Succeeded, "Stopping must end the background winws2 process.");
        await fixture.AssertNoEngine();
        Check(!Directory.EnumerateFiles(installation.Directory, "zapretiks-*.cmd").Any() &&
            await File.ReadAllTextAsync(Path.Combine(installation.Directory, "general.bat")) == original,
            "The original BAT must be preserved and temporary launchers removed.");
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    internal static bool HasConsoleWindow() => GetConsoleWindow() != 0;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture(ZapretInstallation installation) : IDisposable
    {
        public ZapretInstallation Installation => installation;
        public string Engine => Path.Combine(installation.Directory, "bin", installation.EngineFileName);
        private readonly FixtureInspector inspector = new();
        private readonly string commandLock = @"Local\Zapretiks.Fixture." + Guid.NewGuid().ToString("N");
        public FlowsealRuntimeController NewController() => new(inspector, false, commandLock);

        public static async Task<Fixture> Create(bool zapret2 = false)
        {
            var root = Directory.CreateTempSubdirectory("Zapretiks job (test) ").FullName;
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "lists"));
            var engine = zapret2 ? "winws2.exe" : "winws.exe";
            if (zapret2)
            {
                var lua = Directory.CreateDirectory(Path.Combine(root, "lua")).FullName;
                foreach (var script in new[] { "blobs.lua", "zapret-lib.lua", "zapret-antidpi.lua" })
                    File.WriteAllText(Path.Combine(lua, script), "");
                File.WriteAllText(Path.Combine(root, "service.bat"), "set \"LOCAL_VERSION=2.0.0\"");
            }
            foreach (var name in new[] { "Zapretiks.Tests.dll", "Zapretiks.Tests.runtimeconfig.json", "Zapretiks.Tests.deps.json",
                "Zapretiks.Core.dll", "Zapretiks.Infrastructure.dll", "Zapretiks.Tests.exe" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(bin, name.EndsWith(".exe") ? engine : name));
            foreach (var name in new[] { "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll" })
                File.WriteAllText(Path.Combine(bin, name), "");
            foreach (var name in new[] { "general.bat", "general (ALT).bat" })
                File.WriteAllText(Path.Combine(root, name), zapret2
                    ? "set \"BIN=%~dp0bin\\\"\r\n@start \"zapret: %~n0\" /min \"%BIN%winws2.exe\" --runtime-test-engine --probe-console\r\n"
                    : "@start \"fixture\" /b \"%~dp0bin\\winws.exe\" --runtime-test-engine\r\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(root, "general (broken).bat"), "@exit /b 1\r\n", Encoding.ASCII);
            return new(await new FlowsealInspector().InspectAsync(root));
        }

        public async Task AssertNoEngine()
        {
            var until = Stopwatch.StartNew();
            while ((await inspector.InspectAsync(installation)).MatchingProcessCount != 0)
            {
                Check(until.Elapsed.TotalSeconds < 5, "The fixture engine must exit when the job closes.");
                await Task.Delay(50);
            }
        }

        public void Dispose()
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    Directory.Delete(installation.Directory, true);
                    return;
                }
                catch (Exception error) when (elapsed.Elapsed.TotalSeconds < 5 &&
                    error is UnauthorizedAccessException or IOException)
                {
                    // Windows may briefly keep the executable mapped after job termination.
                    Thread.Sleep(100);
                }
            }
        }
    }

    // Any real Flowseal installation on the test machine is unrelated to the temporary fixture.
    private sealed class FixtureInspector : IZapretRuntimeInspector
    {
        private readonly FlowsealRuntimeInspector actual = new();
        public async Task<ZapretRuntimeStatus> InspectAsync(ZapretInstallation? installation, CancellationToken cancellationToken = default)
        {
            var snapshot = await actual.InspectAsync(installation, cancellationToken);
            return new(snapshot.MatchingProcessCount > 0 ? ZapretRuntimeState.Running : ZapretRuntimeState.NotRunning,
                MatchingProcessCount: snapshot.MatchingProcessCount);
        }
    }
}
