using System.Text;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

// Neither a local path nor an argument list is part of the privileged startup contract.
// The desktop client reads its own data. Only the eight named text lists travel to the worker.
internal sealed record LoginInputs(byte[]?[] Lists, byte[]? Ports, byte[]? Youtube)
{
    internal const int MessageLimit = 48 * 1024 * 1024;
    private const int DataLimit = 32 * 1024 * 1024;
    private const int FlagLimit = 4096;
    private static readonly string[] Names =
    [
        "list-general.txt", "list-exclude.txt", "list-google.txt", "ipset-all.txt", "ipset-exclude.txt",
        "list-general-user.txt", "list-exclude-user.txt", "ipset-exclude-user.txt"
    ];

    public static LoginInputs Read(string directory)
    {
        var lists = Names.Select(name => ListTransaction.Read(Path.Combine(directory, "lists", name))).ToArray();
        return new(lists, ListTransaction.Read(Path.Combine(directory, "utils", "game_filter.enabled"), FlagLimit),
            ListTransaction.Read(Path.Combine(directory, "utils", "youtube_ws.enabled"), FlagLimit));
    }

    public (GameFilter Game, string YoutubeMode) Validate()
    {
        if (Lists is null || Lists.Length != Names.Length || Lists.Take(5).Any(data => data is null) ||
            Lists.Any(data => data is not null && (data.Length > ListTransaction.MaxListBytes || data.Contains((byte)0))) ||
            Lists.Sum(data => (long)(data?.Length ?? 0)) > DataLimit ||
            Ports is { Length: > FlagLimit } || Youtube is { Length: > FlagLimit })
            throw new InvalidDataException("Проверьте размер и формат списков zapret.");

        var mode = Youtube is null ? "mode=ws-disorder" :
            Encoding.UTF8.GetString(Youtube).TrimStart('\uFEFF').Trim().ToLowerInvariant();
        if (mode is not ("mode=disabled" or "mode=ws-fake" or "mode=ws-disorder" or "mode=ws-disorder2"))
            throw new InvalidDataException("Неизвестный режим YouTube в папке utils.");
        return (GameFilter.Parse(Ports), mode[5..]);
    }

    // Only called on the private, administrator-owned copy. Never follow a client-supplied filename.
    public void WriteLists(string privateRoot)
    {
        Validate();
        for (int i = 0; i < Names.Length; i++)
        {
            var path = Path.Combine(privateRoot, "lists", Names[i]);
            var data = Lists[i] ?? Encoding.ASCII.GetBytes(Names[i].StartsWith("ipset-", StringComparison.Ordinal)
                ? "203.0.113.113/32\r\n" : "domain.example.abc\r\n");
            var previous = ListTransaction.Read(path);
            if (previous is null || !previous.AsSpan().SequenceEqual(data))
                ListTransaction.ReplaceChecked(path, previous, data);
        }
    }
}
