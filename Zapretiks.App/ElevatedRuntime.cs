using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Zapretiks.Core;
using Zapretiks.Infrastructure;
using static Zapretiks.Infrastructure.RuntimeWire;

namespace Zapretiks.App;

internal sealed class ElevatedRuntime(Func<CancellationToken, Task<RuntimeChannel>>? openChannel = null) : IZapretRuntimeController
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim operations = new(1, 1);
    private RuntimeChannel? active;
    private RuntimeChannel? inspection;
    private ManagedZapretRun? current;

    internal string? BundledDirectory { get; init; }
    internal Func<bool>? QuietEnabled { get; init; }
    internal bool RequireQuietLogin { get; set; }
    internal bool ScheduledActive => active is { Scheduled: true, IsAlive: true };

    public ManagedZapretRun? Current => active?.IsAlive == true ? current : null;

    public Task<RuntimeControlResult> StartAsync(ZapretInstallation installation, string strategyFile, CancellationToken cancellationToken = default) =>
        ExecuteAsync(new(RuntimeCommand.Start, installation.Directory, strategyFile), cancellationToken);

    public Task<RuntimeControlResult> SwitchAsync(ZapretInstallation installation, string strategyFile, CancellationToken cancellationToken = default) =>
        ExecuteAsync(new(RuntimeCommand.Switch, installation.Directory, strategyFile), cancellationToken);

    public Task<RuntimeControlResult> RestartAsync(ZapretInstallation installation, ManagedZapretRun run, CancellationToken cancellationToken = default) =>
        ExecuteAsync(new(RuntimeCommand.Restart, installation.Directory), cancellationToken, run);

    public Task<RuntimeControlResult> StopAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(new(RuntimeCommand.Stop), cancellationToken);

    public Task<RuntimeControlResult> StopExternalAsync(IReadOnlyList<ZapretProcessIdentity> targets, CancellationToken cancellationToken = default) =>
        ExecuteAsync(new(RuntimeCommand.StopExternal, Targets: targets.Where(target => target.ProcessId != Current?.ProcessId).ToArray()),
            cancellationToken);

    // Inspection-only workers never accept start, switch or stop commands. A running strategy
    // already has an authenticated worker, so checking it needs no further UAC prompt.
    public async Task<ZapretRuntimeStatus?> InspectAsync(ZapretInstallation? installation, bool allowPrompt)
    {
        var token = lifetime.Token;
        await operations.WaitAsync(token);
        try
        {
            var channel = active;
            if (channel?.IsAlive != true)
            {
                if (inspection?.IsAlive != true)
                {
                    if (!allowPrompt)
                        return null;
                    CloseInspection();
                    inspection = await (openChannel ?? RuntimeChannel.OpenAsync)(token);
                }
                channel = inspection;
            }

            var request = channel.Scheduled ? new RuntimeRequest(RuntimeCommand.Inspect) :
                new RuntimeRequest(RuntimeCommand.Inspect, installation?.Directory,
                EngineFileName: installation is { IsValid: true } ? installation.EngineFileName : null);
            return await channel.SendAsync<ZapretRuntimeStatus>(request, token);
        }
        catch
        {
            CloseInspection();
            throw;
        }
        finally
        {
            operations.Release();
        }
    }

    public void CloseInspection()
    {
        inspection?.Dispose();
        inspection = null;
    }

    private async Task<RuntimeControlResult> ExecuteAsync(RuntimeRequest request, CancellationToken cancellationToken,
        ManagedZapretRun? expectedRun = null)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var token = cancellation.Token;
        await operations.WaitAsync(token);
        RuntimeChannel? newChannel = null;
        var external = request.Command == RuntimeCommand.StopExternal;
        try
        {
            if (request.Command == RuntimeCommand.Start && Current is not null)
                return new(false, "Zapretiks уже управляет запущенной стратегией.");
            if (expectedRun is not null && !ReferenceEquals(expectedRun, Current))
                return new(false, "Работающая стратегия изменилась. Обновите статус.");
            if (external && request.Targets is not { Length: > 0 })
                return new(false, "Внешний zapret уже завершился.");

            var channel = active;
            var starting = request.Command == RuntimeCommand.Start;
            var bundled = BundledDirectory is not null &&
                StringComparer.OrdinalIgnoreCase.Equals(BundledDirectory, request.Directory);
            if (starting && RequireQuietLogin && !bundled)
                return new(false, "Тихий запуск доступен только для встроенной сборки.");
            bool scheduled = starting ? bundled && (RequireQuietLogin || QuietEnabled?.Invoke() == true)
                : !external && channel?.Scheduled == true;
            LoginInputs? input = null;
            if (scheduled && request.Command is RuntimeCommand.Start or RuntimeCommand.Restart or RuntimeCommand.Switch)
            {
                var strategy = request.Strategy ?? expectedRun?.StrategyFile;
                if (!bundled || strategy is null)
                    return new(false, "Проверьте выбранную стратегию встроенной сборки.");
                try
                {
                    input = await Task.Run(() =>
                    {
                        if (!BundledFlowseal.IsStockStrategy(BundledDirectory!, strategy))
                            throw new InvalidDataException("Для фонового запуска выберите неизменённую встроенную стратегию.");
                        var data = LoginInputs.Read(BundledDirectory!);
                        data.Validate();
                        return data;
                    }, token);
                }
                catch (InvalidDataException error) { return new(false, error.Message); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return new(false, "Не удалось прочитать списки встроенной сборки.");
                }
            }

            if (starting || external)
                channel = newChannel = scheduled ? await RuntimeChannel.OpenLoginAsync(token)
                    : await (openChannel ?? RuntimeChannel.OpenAsync)(token);
            else if (channel?.IsAlive != true)
                return new(false, "Запущенная стратегия уже завершилась.");

            var response = await channel.SendAsync<RuntimeResponse>(
                scheduled ? request with { Directory = null } : request, token, input);
            if (scheduled && response.Run is { } workerRun)
                response = response with { Run = workerRun with { Directory = BundledDirectory! } };
            if (!external)
            {
                if (!ReferenceEquals(active, channel))
                    active?.Dispose();
                active = response.Run is null ? null : channel;
                current = response.Run;
                if (active is not null)
                    newChannel = null;
                else if (newChannel is null)
                    channel.Dispose();
            }
            return response.Result;
        }
        catch (InvalidOperationException error) when (request.Command == RuntimeCommand.Start && newChannel is null)
        {
            return new(false, error.Message);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return new(false, "Запрос прав администратора отменён.") { Cancelled = true };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(false, "Компонент управления zapret не ответил. Повторите попытку.");
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            if (!external && newChannel is null)
                CloseActive();
            return new(false, error is Win32Exception windows
                ? $"Windows не смогла открыть компонент управления zapret (код {windows.NativeErrorCode})."
                : "Не удалось связаться с компонентом управления zapret. Обновите статус и повторите попытку.");
        }
        finally
        {
            newChannel?.Dispose();
            operations.Release();
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        CloseInspection();
        CloseActive();
    }

    private void CloseActive()
    {
        active?.Dispose();
        active = null;
        current = null;
    }
}

internal sealed class RuntimeChannel(NamedPipeServerStream pipe, Process? worker, SafeProcessHandle? loginProcess = null) : IDisposable
{
    private const int ConnectTimeout = 12_000;
    internal const string WorkerArgument = "--runtime-worker";
    private const string PipePrefix = "Zapretiks.Runtime.";

    public bool Scheduled => loginProcess is not null;
    public bool IsAlive => pipe.IsConnected && (loginProcess is null ? !worker!.HasExited :
        WindowsRuntimeProcessSource.IsAlive(loginProcess));

    public static async Task<RuntimeChannel> OpenLoginAsync(CancellationToken token)
    {
        var server = new NamedPipeServerStream(LoginLocation.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance | PipeOptions.CurrentUserOnly);
        try
        {
            await Task.Run(LoginTask.Run, token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await server.WaitForConnectionAsync(timeout.Token);
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var peer))
                throw new IOException("Не удалось проверить фоновый компонент.");
            return new RuntimeChannel(server, null,
                WindowsRuntimeProcessSource.OpenVerifiedProcess(checked((int)peer), LoginLocation.Executable));
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public static async Task<RuntimeChannel> OpenAsync(CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        const PipeAccessRights connectionRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            connectionRights, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(PipePrefix + id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
        Process? worker = null;
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "Zapretiks.App.exe");
            if (!File.Exists(executable))
                throw new InvalidOperationException("Run the installed app host to enable elevation.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { WorkerArgument, id, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            };
            worker = await Task.Run(() => Process.Start(start), token) ?? throw new IOException("Windows returned no worker process.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            await pipe.WaitForConnectionAsync(timeout.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) || peer != worker.Id)
                throw new IOException("Unexpected runtime worker.");
            return new(pipe, worker);
        }
        catch
        {
            pipe.Dispose();
            worker?.Dispose();
            throw;
        }
    }

    public async Task<T> SendAsync<T>(RuntimeRequest request, CancellationToken token, LoginInputs? input = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (Scheduled) timeout.CancelAfter(TimeSpan.FromSeconds(45));
        await WriteAsync(pipe, request, timeout.Token);
        if (input is not null) await WriteAsync(pipe, input, timeout.Token, LoginInputs.MessageLimit);
        return await ReadAsync<T>(pipe, timeout.Token);
    }

    public static async Task<int> RunWorkerAsync(string[] arguments)
    {
        if (arguments.Length != 3 || !Guid.TryParseExact(arguments[1], "N", out var id) ||
            !int.TryParse(arguments[2], out var ownerId) || ownerId <= 0 || !FlowsealRuntimeController.IsElevated)
            return 1;

        try
        {
            const PipeAccessRights connectionRights = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
            using var owner = Process.GetProcessById(ownerId);
            if (!StringComparer.OrdinalIgnoreCase.Equals(owner.MainModule?.FileName, Environment.ProcessPath))
                return 1;
            // The medium-integrity UI must not be able to impersonate this elevated client.
            await using var pipe = new NamedPipeClientStream(".", PipePrefix + id.ToString("N"), connectionRights,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(ConnectTimeout);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var peer) || peer != ownerId)
                return 1;

            using var lifetime = new CancellationTokenSource();
            var serving = ServeAsync(pipe, lifetime.Token);
            var ownerExited = owner.WaitForExitAsync(lifetime.Token);
            await Task.WhenAny(serving, ownerExited);
            lifetime.Cancel();
            await serving;
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception error) when (error is IOException or TimeoutException or Win32Exception or ArgumentException or
            UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return 1;
        }
    }

    private static async Task ServeAsync(PipeStream pipe, CancellationToken token)
    {
        var request = await ReadAsync<RuntimeRequest>(pipe, token);
        if (request.Command == RuntimeCommand.Inspect)
        {
            while (request.Command == RuntimeCommand.Inspect)
            {
                await ReportStatusAsync(pipe, request, token);
                request = await ReadAsync<RuntimeRequest>(pipe, token);
            }
            return;
        }

        using var control = new FlowsealRuntimeController();
        if (request.Command == RuntimeCommand.StopExternal && request.Targets is { Length: > 0 } targets)
        {
            await WriteAsync(pipe, new RuntimeResponse(await control.StopExternalAsync(targets, token), null), token);
            return;
        }
        if (request.Command != RuntimeCommand.Start || request.Directory is null || request.Strategy is null ||
            !Path.IsPathFullyQualified(request.Directory))
            return;

        var folderInspector = new FlowsealInspector();
        var installation = await folderInspector.InspectAsync(request.Directory, token);
        var result = await control.StartAsync(installation, request.Strategy, token);
        await WriteAsync(pipe, new RuntimeResponse(result, control.Current), token);
        while (control.Current is not null)
        {
            var next = await ReadWhileRunningAsync(pipe, control, token);
            if (next is null)
                return;
            if (next.Command == RuntimeCommand.Inspect)
            {
                await ReportStatusAsync(pipe, next, token);
                continue;
            }
            var run = control.Current;
            result = next.Command switch
            {
                RuntimeCommand.Switch when next.Strategy is { } strategy =>
                    await control.SwitchAsync(installation, strategy, token),
                RuntimeCommand.Restart when run is not null => await control.RestartAsync(installation, run, token),
                RuntimeCommand.Stop => await control.StopAsync(token),
                _ => new(false, "Команда управления zapret недоступна.")
            };
            await WriteAsync(pipe, new RuntimeResponse(result, control.Current), token);
        }
    }

    private static async Task ReportStatusAsync(PipeStream pipe, RuntimeRequest request, CancellationToken token)
    {
        // The path is used only for comparison with the two engine image names.
        // Never open files from an unprivileged inspection request.
        var installation = request.Directory is null ? null :
            new ZapretInstallation(request.Directory, request.EngineFileName is not null, null, [], [])
            {
                EngineFileName = request.EngineFileName ?? "winws.exe"
            };
        var status = await new FlowsealRuntimeInspector().InspectAsync(installation, token);
        await WriteAsync(pipe, status, token);
    }

    private static async Task<RuntimeRequest?> ReadWhileRunningAsync(PipeStream pipe, IZapretRuntimeController control, CancellationToken token)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = ReadAsync<RuntimeRequest>(pipe, reading.Token);
        while (!pending.IsCompleted && control.Current is not null)
        {
            await Task.WhenAny(pending, Task.Delay(750, token));
            token.ThrowIfCancellationRequested();
        }
        if (pending.IsCompleted)
            return await pending;
        reading.Cancel();
        try { await pending; }
        catch (OperationCanceledException) { }
        return null;
    }

    public void Dispose()
    {
        pipe.Dispose();
        worker?.Dispose();
        loginProcess?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
