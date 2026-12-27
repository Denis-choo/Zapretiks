using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Zapretiks.Core;
using Zapretiks.Infrastructure;
using static Zapretiks.Infrastructure.RuntimeWire;

namespace Zapretiks.Login;

// A scheduled instance handles one session of the interactive user. It never accepts a path,
// a command line, an external process ID or an instruction to install/update software.
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 0 || !FlowsealRuntimeController.IsElevated ||
                !StringComparer.OrdinalIgnoreCase.Equals(Environment.ProcessPath, LoginLocation.Executable))
                return 1;

            using var pipe = new NamedPipeClientStream(".", LoginLocation.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(15000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var ownerId)) return 1;
            using var owner = Process.GetProcessById(ownerId);
            using var self = Process.GetCurrentProcess();
            var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "client.txt"));
            if (self.SessionId != owner.SessionId ||
                !StringComparer.OrdinalIgnoreCase.Equals(owner.MainModule?.FileName, expected)) return 1;

            using var lifetime = new CancellationTokenSource();
            var serving = ServeAsync(pipe, lifetime.Token);
            var exited = owner.WaitForExitAsync(lifetime.Token);
            await Task.WhenAny(serving, exited);
            lifetime.Cancel();
            await serving;
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 1; } // A WinExe must never open an error dialog at sign-in.
    }

    private static async Task ServeAsync(PipeStream pipe, CancellationToken token)
    {
        // The engine must not resolve modules, hooks or Lua paths from the user's environment.
        var system = Environment.SystemDirectory;
        var windows = Path.GetDirectoryName(system)!;
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
            if (!key.StartsWith('=')) Environment.SetEnvironmentVariable(key, null);
        Environment.SetEnvironmentVariable("SystemRoot", windows);
        Environment.SetEnvironmentVariable("WINDIR", windows);
        Environment.SetEnvironmentVariable("SystemDrive", Path.GetPathRoot(windows)!.TrimEnd('\\'));
        Environment.SetEnvironmentVariable("PATH", system);
        Environment.SetEnvironmentVariable("TEMP", AppContext.BaseDirectory);
        Environment.SetEnvironmentVariable("TMP", AppContext.BaseDirectory);

        var installation = await new BundledFlowseal(AppContext.BaseDirectory, new FlowsealInspector()).PrepareAsync(token);
        if (!installation.IsValid) throw new InvalidDataException();
        LoginInputs? input = null;
        using var controller = new FlowsealRuntimeController
        {
            LaunchJob = (directory, strategy) =>
            {
                var arguments = BundledStartup.Arguments(installation, strategy, input!);
                input!.WriteLists(directory);
                return WindowsStrategyJob.LaunchEngine(Path.Combine(directory, "bin"), arguments);
            }
        };
        bool first = true;
        do
        {
            var request = await ReadAsync<RuntimeRequest>(pipe, token);
            if (request.Directory is not null || request.EngineFileName is not null || request.Targets is not null ||
                first != (request.Command == RuntimeCommand.Start)) return;
            first = false;
            if (request.Command == RuntimeCommand.Inspect)
            {
                await WriteAsync(pipe, await new FlowsealRuntimeInspector().InspectAsync(installation, token), token);
                continue;
            }

            var run = controller.Current;
            RuntimeControlResult result;
            try
            {
                if (request.Command is RuntimeCommand.Start or RuntimeCommand.Switch or RuntimeCommand.Restart)
                {
                    var strategy = request.Command == RuntimeCommand.Restart ? run?.StrategyFile : request.Strategy;
                    var next = await ReadAsync<LoginInputs>(pipe, token, LoginInputs.MessageLimit);
                    // Validate before stopping a working strategy.
                    if (strategy is null) return;
                    _ = BundledStartup.Arguments(installation, strategy, next);
                    input = next;
                }
                result = request.Command switch
                {
                    RuntimeCommand.Start => await controller.StartAsync(installation, request.Strategy!, token),
                    RuntimeCommand.Switch => await controller.SwitchAsync(installation, request.Strategy!, token),
                    RuntimeCommand.Restart when run is not null => await controller.RestartAsync(installation, run, token),
                    RuntimeCommand.Stop => await controller.StopAsync(token),
                    _ => new(false, "Недоступная команда автозапуска.")
                };
            }
            catch (InvalidDataException error) { result = new(false, error.Message); }
            await WriteAsync(pipe, new RuntimeResponse(result, controller.Current), token);
        } while (controller.Current is not null);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out int processId);
}
