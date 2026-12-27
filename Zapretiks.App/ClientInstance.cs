using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;

namespace Zapretiks.App;

// A launch from a shortcut should reopen the tray window, not create another runtime owner.
// Each demo library has a different data directory. Elevated runtime workers never enter here.
internal sealed class ClientInstance : IDisposable
{
    private readonly EventWaitHandle activation;
    private RegisteredWaitHandle? listener;
    private bool disposed;

    public ClientInstance(string directory, bool background)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, "Zapretiks.Open." + key,
            new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true }, out var created);
        IsFirst = created;
        if (!IsFirst && !background)
            activation.Set();
    }

    public bool IsFirst { get; }

    public void Listen(Dispatcher dispatcher, Action open)
    {
        listener = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) =>
        {
            if (!dispatcher.HasShutdownStarted)
                dispatcher.BeginInvoke(() => { if (!disposed) open(); });
        }, null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        disposed = true;
        listener?.Unregister(null);
        activation.Dispose();
    }
}
