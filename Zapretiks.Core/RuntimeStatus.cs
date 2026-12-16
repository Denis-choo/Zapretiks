namespace Zapretiks.Core;

public enum ZapretRuntimeState
{
    Disconnected,
    Unavailable,
    Unknown,
    NotRunning,
    Running
}

public sealed record ZapretProcessIdentity(int ProcessId, string ExecutablePath, long CreationTime);

/// <summary>A process snapshot, with counts relative to the connected installation.</summary>
public sealed record ZapretRuntimeStatus(
    ZapretRuntimeState State,
    int MatchingProcessCount = 0,
    int OtherProcessCount = 0,
    int UnresolvedProcessCount = 0,
    int AccessDeniedProcessCount = 0,
    DateTimeOffset? CheckedAt = null)
{
    public bool EnumerationAccessDenied { get; init; }
    public bool AccessDenied => EnumerationAccessDenied || AccessDeniedProcessCount > 0;
    public IReadOnlyList<ZapretProcessIdentity> IdentifiedProcesses { get; init; } = [];
}

public interface IZapretRuntimeInspector
{
    Task<ZapretRuntimeStatus> InspectAsync(
        ZapretInstallation? installation,
        CancellationToken cancellationToken = default);
}
