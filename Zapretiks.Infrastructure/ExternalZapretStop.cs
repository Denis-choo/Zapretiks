using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

internal sealed partial class WindowsRuntimeProcessSource
{
    internal static RuntimeControlResult StopExternal(IReadOnlyList<ZapretProcessIdentity> targets, int? managedProcessId,
        CancellationToken cancellationToken)
    {
        var stopped = 0;
        var failed = 0;
        foreach (var target in targets.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target is null || target.ProcessId <= 0 || target.CreationTime <= 0 || target.ProcessId == managedProcessId)
            {
                failed++;
                continue;
            }

            var result = StopExactProcess(target);
            if (result == StopResult.Stopped)
                stopped++;
            else if (result == StopResult.Failed)
                failed++;
        }

        if (failed > 0)
            return new(false, stopped > 0
                ? $"Остановлено процессов: {stopped}. Не удалось остановить: {failed}."
                : "Не удалось остановить внешний zapret. Проверьте обновлённый статус и повторите попытку.");
        return new(true, stopped > 0 ? "Внешний zapret остановлен." : "Внешний zapret уже завершился.");
    }

    private enum StopResult { Stopped, AlreadyExited, Failed }

    private static StopResult StopExactProcess(ZapretProcessIdentity target)
    {
        var expectedPath = FlowsealRuntimeInspector.NormalizePath(target.ExecutablePath);
        var fileName = Path.GetFileName(expectedPath);
        if (expectedPath is null || (!string.Equals(fileName, FlowsealInspector.Zapret1Engine, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fileName, FlowsealInspector.Zapret2Engine, StringComparison.OrdinalIgnoreCase)))
            return StopResult.Failed;

        const uint terminateAccess = 1;
        using var handle = OpenProcess(QueryLimited | SynchronizeAccess | terminateAccess, false, target.ProcessId);
        if (handle.IsInvalid)
            return Marshal.GetLastWin32Error() == InvalidProcessId ? StopResult.AlreadyExited : StopResult.Failed;

        if (WaitForSingleObject(handle, 0) == 0)
            return StopResult.AlreadyExited;
        var path = FlowsealRuntimeInspector.NormalizePath(ReadImagePath(handle));
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedPath, path) || ReadCreationTime(handle) != target.CreationTime)
            return StopResult.Failed;

        // Check and stop through the same handle. A replacement with the same PID cannot be terminated.
        var requested = RequestServiceStop(target.ProcessId, handle) ?? TerminateProcess(handle, 0);
        return WaitForSingleObject(handle, requested ? 5000u : 0) == 0 ? StopResult.Stopped : StopResult.Failed;
    }

    // Flowseal can register winws as the zapret service. Let SCM stop that service without changing its startup setting.
    // A null return means the verified process is not the process of that service.
    private static bool? RequestServiceStop(int processId, SafeProcessHandle process)
    {
        const uint connect = 1, queryStatus = 4, stopAccess = 0x20, stopControl = 1, stopPending = 3;
        using var manager = OpenSCManagerW(null, null, connect);
        if (manager.IsInvalid)
            return null;
        using var query = OpenServiceW(manager, "zapret", queryStatus);
        if (query.IsInvalid || !ReadServiceStatus(query, out var status) || status.ProcessId != processId)
            return null;
        if (status.CurrentState == stopPending)
            return true;

        using var service = OpenServiceW(manager, "zapret", queryStatus | stopAccess);
        if (service.IsInvalid || !ReadServiceStatus(service, out status) || status.ProcessId != processId ||
            WaitForSingleObject(process, 0) != WaitTimeout)
            return false;
        return ControlService(service, stopControl, out _);
    }

    private static bool ReadServiceStatus(ServiceHandle service, out ServiceStatusProcess status) =>
        QueryServiceStatusEx(service, 0, out status, Marshal.SizeOf<ServiceStatusProcess>(), out _);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
        public uint ProcessId, ServiceFlags;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int infoLevel,
        out ServiceStatusProcess status, int bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ServiceHandle service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint service);
}
