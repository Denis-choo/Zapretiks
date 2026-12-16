using System.Security.Cryptography;
using System.Text;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

// The block is ASCII. Latin-1 gives every byte of the surrounding user file a
// reversible representation, including legacy Windows comments and mixed line endings.
internal sealed record ManagedList(byte[]? Original, byte[]? Manual, string[] Owned)
{
    private const string Begin = "# Zapretiks begin v1 ";
    private const string End = "# Zapretiks end v1";
    private const string Bom = "\u00ef\u00bb\u00bf";
    private const string ParkedMode = "ipset-none";
    internal const string IpSetName = "ipset-all.txt";
    internal const string DisabledIp = "203.0.113.113";
    internal bool RestoresDisabledIpSet { get; init; }

    internal static ManagedList Read(string name, byte[]? bytes)
    {
        if (bytes is null)
            return new(null, null, []);
        if (bytes.Contains((byte)0) || bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x1f, 0x8b]))
            throw new InvalidDataException($"Список {name} должен быть обычным текстовым файлом.");

        var text = Encoding.Latin1.GetString(bytes);
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        var end = text.IndexOf(End, StringComparison.Ordinal);
        if (start < 0 && end < 0)
            return new(bytes, bytes, []);

        var damaged = new InvalidDataException($"В {name} изменён блок Zapretiks. Вынесите свои адреса за его границы и восстановите блок из резервной копии.");
        if (start < 0 || end < start || !AtLineStart(text, start) || !AtLineStart(text, end) ||
            text.IndexOf(Begin, start + Begin.Length, StringComparison.Ordinal) >= 0 ||
            text.IndexOf(End, end + End.Length, StringComparison.Ordinal) >= 0)
            throw damaged;

        var headerEnd = text.IndexOf('\n', start);
        if (headerEnd < 0 || headerEnd >= end)
            throw damaged;
        var header = text[(start + Begin.Length)..headerEnd].TrimEnd('\r').Split(' ');
        var entries = text[(headerEnd + 1)..end].Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).ToArray();
        if (header.Length < 2 || entries.Length == 0)
            throw damaged;
        string? parkedMarker = null;
        if (name == IpSetName && header is [ParkedMode, _, var parked] && parked.Length <= 172)
        {
            try { parkedMarker = Encoding.Latin1.GetString(Convert.FromBase64String(parked)); }
            catch (FormatException) { throw damaged; }
            if (FindDisabledMarker(parkedMarker) is not { Start: 0 } marker || marker.Length != parkedMarker.Length ||
                header[1] != Digest(entries, parked))
                throw damaged;
        }
        else if (header.Length != 2 || header[0] is not ("new" or "existing") || header[1] != Digest(entries))
        {
            throw damaged;
        }
        var tail = end + End.Length;
        if (text.AsSpan(tail).StartsWith("\r\n")) tail += 2;
        else if (text.AsSpan(tail).StartsWith("\n")) tail++;
        else if (tail != text.Length) throw damaged;
        var manualText = text.Remove(start, tail - start);
        if (parkedMarker is not null && HasManualNetworks(manualText))
            parkedMarker = null;
        var restoresDisabledIpSet = parkedMarker is not null;
        var newline = text[headerEnd - 1] == '\r' ? "\r\n" : "\n";
        if (parkedMarker is not null)
        {
            // A comment may have been appended while the original marker had no line ending.
            var separator = tail < text.Length && !parkedMarker.EndsWith('\n') ? newline : "";
            manualText = manualText.Insert(start, parkedMarker + separator);
        }
        else if (name == IpSetName && header[0] == "existing" && !DataLines(manualText).Any() &&
            !manualText.Contains(DisabledIp + "/32", StringComparison.Ordinal))
        {
            // If manual addresses were removed while our block was active, uninstalling must not enable IPSet any.
            var offset = manualText.StartsWith(Bom, StringComparison.Ordinal) ? Bom.Length : 0;
            manualText = manualText.Insert(offset, DisabledIp + "/32" + newline);
            restoresDisabledIpSet = true;
        }
        var manual = Encoding.Latin1.GetBytes(manualText);
        return new(bytes, manual.Length == 0 && header[0] == "new" ? null : manual, entries)
        {
            RestoresDisabledIpSet = restoresDisabledIpSet
        };
    }

    private static bool AtLineStart(string text, int offset) => offset == 0 || text[offset - 1] == '\n' ||
        offset == Bom.Length && text.StartsWith(Bom, StringComparison.Ordinal);

    internal string? ManualText => Manual is null ? null : Encoding.UTF8.GetString(Manual).TrimStart('\uFEFF');

    internal byte[]? WithEntries(string name, IReadOnlyList<string> entries)
    {
        if (Owned.SequenceEqual(entries))
            return Original;
        if (entries.Count == 0)
            return Manual;
        var text = Manual is null ? "" : Encoding.Latin1.GetString(Manual);
        var split = text.StartsWith(Bom, StringComparison.Ordinal) ? Bom.Length : 0;
        var newline = text.Contains('\n') && !text.Contains("\r\n", StringComparison.Ordinal) ? "\n" : "\r\n";
        var origin = Manual is null ? "new" : "existing";
        if (name == IpSetName && FindDisabledMarker(text) is { } marker)
        {
            // Flowseal searches for the literal sentinel even in comments. Store its bytes as base64.
            var parked = Convert.ToBase64String(Encoding.Latin1.GetBytes(text.Substring(marker.Start, marker.Length)));
            var replacement = $"{Begin}{ParkedMode} {Digest(entries, parked)} {parked}{newline}{string.Join(newline, entries)}{newline}{End}{newline}";
            return Encoding.Latin1.GetBytes(text.Remove(marker.Start, marker.Length).Insert(marker.Start, replacement));
        }
        var block = $"{Begin}{origin} {Digest(entries)}{newline}{string.Join(newline, entries)}{newline}{End}{newline}";
        return Encoding.Latin1.GetBytes(text.Insert(split, block));
    }

    internal static bool IsDisabledIpSet(string? contents) => contents is not null && FindDisabledMarker(contents) is not null;

    private static (int Start, int Length)? FindDisabledMarker(string text)
    {
        var start = text.StartsWith(Bom, StringComparison.Ordinal) ? Bom.Length : 0;
        (int Start, int Length)? marker = null;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            var line = text.AsSpan(start, end - start).Trim();
            if (line.Length > 0 && line[0] is not ('#' or ';' or '/'))
            {
                if (marker is not null || end - start > 128 ||
                    (!line.SequenceEqual(DisabledIp) && !line.SequenceEqual(DisabledIp + "/32")))
                    return null;
                marker = (start, end - start);
            }
            else if (line.Contains(DisabledIp + "/32", StringComparison.Ordinal))
                return null;
            start = end;
        }
        return marker;
    }

    private static bool HasManualNetworks(string text)
    {
        foreach (var line in DataLines(text))
        {
            var separator = line.AsSpan().IndexOfAny(' ', '\t');
            var token = separator < 0 ? line : line[..separator];
            if (ProfileValidation.NormalizeNetwork(token) is { } network && network != DisabledIp)
                return true;
        }
        return false;
    }

    private static IEnumerable<string> DataLines(string text) => (text.StartsWith(Bom, StringComparison.Ordinal) ? text[Bom.Length..] : text)
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(line => line[0] is not ('#' or ';' or '/'));

    private static string Digest(IEnumerable<string> entries, string? parked = null)
    {
        var contents = string.Join('\n', entries);
        if (parked is not null)
            contents = parked + "\n" + contents;
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(contents)));
    }
}
