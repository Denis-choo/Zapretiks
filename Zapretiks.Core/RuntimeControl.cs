namespace Zapretiks.Core;

public sealed record ManagedZapretRun(string Directory, string StrategyFile)
{
    public int? ProcessId { get; init; }
}

public sealed record RuntimeControlResult(bool Succeeded, string Message)
{
    public bool Cancelled { get; init; }
}

/// <summary>Owns the strategy launched by this client and can stop explicitly confirmed external processes.</summary>
public interface IZapretRuntimeController : IDisposable
{
    ManagedZapretRun? Current { get; }
    Task<RuntimeControlResult> StartAsync(ZapretInstallation installation, string strategyFile,
        CancellationToken cancellationToken = default);
    Task<RuntimeControlResult> SwitchAsync(ZapretInstallation installation, string strategyFile,
        CancellationToken cancellationToken = default);
    /// <summary>Restarts the active strategy identified by the instance returned from <see cref="Current"/>.</summary>
    Task<RuntimeControlResult> RestartAsync(ZapretInstallation installation, ManagedZapretRun run,
        CancellationToken cancellationToken = default);
    Task<RuntimeControlResult> StopAsync(CancellationToken cancellationToken = default);
    Task<RuntimeControlResult> StopExternalAsync(IReadOnlyList<ZapretProcessIdentity> targets,
        CancellationToken cancellationToken = default);
}
