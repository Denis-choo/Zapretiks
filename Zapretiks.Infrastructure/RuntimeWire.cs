using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

internal enum RuntimeCommand { Start, Switch, Restart, Stop, StopExternal, Inspect }

internal sealed record RuntimeRequest(RuntimeCommand Command, string? Directory = null, string? Strategy = null,
    ZapretProcessIdentity[]? Targets = null, string? EngineFileName = null);

internal sealed record RuntimeResponse(RuntimeControlResult Result, ManagedZapretRun? Run);

internal static class RuntimeWire
{
    private const int MaxMessageBytes = 256 * 1024;

    internal static async Task<T> ReadAsync<T>(PipeStream pipe, CancellationToken token, int limit = MaxMessageBytes)
    {
        var header = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(header, token);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > limit)
            throw new InvalidDataException("Invalid runtime message length.");
        var payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, token);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Empty runtime message.");
    }

    internal static async Task WriteAsync<T>(PipeStream pipe, T value, CancellationToken token, int limit = MaxMessageBytes)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > limit)
            throw new InvalidDataException("Runtime message is too long.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await pipe.WriteAsync(header, token);
        await pipe.WriteAsync(payload, token);
    }
}
