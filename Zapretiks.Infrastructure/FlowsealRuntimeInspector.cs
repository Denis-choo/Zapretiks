using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed class FlowsealRuntimeInspector : IZapretRuntimeInspector
{
    private readonly IRuntimeProcessSource processes;

    public FlowsealRuntimeInspector() : this(new WindowsRuntimeProcessSource()) { }

    internal FlowsealRuntimeInspector(IRuntimeProcessSource processes) => this.processes = processes;

    public Task<ZapretRuntimeStatus> InspectAsync(ZapretInstallation? installation,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Inspect(installation, cancellationToken), cancellationToken);

    private ZapretRuntimeStatus Inspect(ZapretInstallation? installation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expectedPath = installation is { IsValid: true }
            ? NormalizePath(Path.Combine(installation.Directory, "bin", installation.EngineFileName)) : null;
        var installationState = installation is null ? ZapretRuntimeState.Disconnected : ZapretRuntimeState.Unavailable;

        RuntimeProcessSnapshot snapshot;
        try
        {
            snapshot = processes.Capture(cancellationToken);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            // OS errors can contain process details. Only aggregate state leaves this service.
            return new(expectedPath is null ? installationState : ZapretRuntimeState.Unknown, CheckedAt: DateTimeOffset.Now)
            {
                EnumerationAccessDenied = error is UnauthorizedAccessException ||
                    error is Win32Exception { NativeErrorCode: 5 }
            };
        }

        cancellationToken.ThrowIfCancellationRequested();
        var matching = 0;
        var other = 0;
        var unresolved = 0;
        var denied = 0;
        var identified = new List<ZapretProcessIdentity>();
        foreach (var process in snapshot.Processes)
        {
            var path = NormalizePath(process.ExecutablePath);
            if (path is null)
            {
                unresolved++;
                if (process.AccessDenied)
                    denied++;
            }
            else if (StringComparer.OrdinalIgnoreCase.Equals(path, expectedPath))
                matching++;
            else
                other++;

            if (path is not null && process.ProcessId > 0 && process.CreationTime > 0)
                identified.Add(new(process.ProcessId, path, process.CreationTime));
        }

        var state = expectedPath is null ? installationState : matching > 0 ? ZapretRuntimeState.Running
            : !snapshot.EnumerationSucceeded || unresolved > 0 ? ZapretRuntimeState.Unknown
            : ZapretRuntimeState.NotRunning;
        return new(state, matching, other, unresolved, denied, DateTimeOffset.Now)
        {
            IdentifiedProcesses = identified.OrderBy(item => item.ProcessId).ToArray()
        };
    }

    internal static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        try
        {
            return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

internal sealed record RuntimeProcessObservation(string? ExecutablePath, bool AccessDenied = false,
    int ProcessId = 0, long CreationTime = 0);
internal sealed record RuntimeProcessSnapshot(bool EnumerationSucceeded, IReadOnlyList<RuntimeProcessObservation> Processes);

internal interface IRuntimeProcessSource
{
    RuntimeProcessSnapshot Capture(CancellationToken cancellationToken);
}

internal sealed partial class WindowsRuntimeProcessSource : IRuntimeProcessSource
{
    private const uint QueryLimited = 0x1000;
    private const uint SynchronizeAccess = 0x100000;
    private const uint WaitTimeout = 258;
    private const int InvalidProcessId = 87, AccessDenied = 5;

    public RuntimeProcessSnapshot Capture(CancellationToken cancellationToken) => OperatingSystem.IsWindows()
        ? CaptureWindows(cancellationToken) : new(false, []);

    [SupportedOSPlatform("windows")]
    private static RuntimeProcessSnapshot CaptureWindows(CancellationToken cancellationToken)
    {
        var observations = new List<RuntimeProcessObservation>();
        CaptureEngine(FlowsealInspector.Zapret1Engine, observations, cancellationToken);
        CaptureEngine(FlowsealInspector.Zapret2Engine, observations, cancellationToken);
        return new(true, observations);
    }

    [SupportedOSPlatform("windows")]
    private static void CaptureEngine(string fileName, List<RuntimeProcessObservation> observations, CancellationToken cancellationToken)
    {
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(fileName));
        try
        {
            foreach (var process in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var observation = ReadProcess(process.Id, fileName);
                    if (observation is not null)
                        observations.Add(observation);
                }
                catch (InvalidOperationException)
                {
                    // The candidate may exit between enumeration and opening its handle.
                }
            }
        }
        finally
        {
            foreach (var process in candidates)
                process.Dispose();
        }

    }

    [SupportedOSPlatform("windows")]
    private static RuntimeProcessObservation? ReadProcess(int processId, string fileName)
    {
        using var handle = OpenProcess(QueryLimited, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            return error == InvalidProcessId ? null : new(null, error == AccessDenied);
        }

        var path = ReadImagePath(handle);
        if (path is null)
        {
            var error = Marshal.GetLastWin32Error();
            return GetExitCodeProcess(handle, out var exited) && exited != 259 ? null : new(null, error == AccessDenied);
        }

        if (!GetExitCodeProcess(handle, out var exitCode))
            return new(null, Marshal.GetLastWin32Error() == AccessDenied);
        if (exitCode != 259)
            return null;

        // A PID may have been reused since GetProcessesByName took its snapshot.
        if (!Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            return null;

        var creationTime = ReadCreationTime(handle);
        return creationTime == 0
            ? new(null, Marshal.GetLastWin32Error() == AccessDenied)
            : new(path, ProcessId: processId, CreationTime: creationTime);
    }

    internal static SafeProcessHandle OpenVerifiedProcess(int id, string expected)
    {
        var handle = OpenProcess(QueryLimited, false, id);
        if (!handle.IsInvalid && StringComparer.OrdinalIgnoreCase.Equals(ReadImagePath(handle), expected))
            return handle;
        handle.Dispose();
        throw new IOException("Путь фонового компонента не совпадает с зарегистрированным.");
    }

    internal static bool IsAlive(SafeProcessHandle handle) =>
        GetExitCodeProcess(handle, out var exitCode) && exitCode == 259; // STILL_ACTIVE

    private static string? ReadImagePath(SafeProcessHandle handle)
    {
        var path = new StringBuilder(32768);
        var size = path.Capacity;
        return QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
    }

    private static long ReadCreationTime(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out var created, out _, out _, out _) ? created : 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        StringBuilder imageName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process,
        out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
