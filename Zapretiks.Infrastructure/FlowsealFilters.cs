using System.Globalization;
using System.Text;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public enum GameFilterMode { Disabled, Tcp, Udp, Both }
public enum IpSetMode { Disabled, List, Any, Solutions }

public sealed record GameFilter(GameFilterMode Mode, string Tcp = GameFilter.DefaultRange, string Udp = GameFilter.DefaultRange)
{
    public const string DefaultRange = "1024-65535";

    // service.bat inserts the values into a command line. Only decimal ports and ranges can be written.
    public static string NormalizePorts(string text, string protocol)
    {
        var error = new InvalidDataException($"{protocol} — укажите порты от 1 до 65535 через запятую, например 3074,5000-5100.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 512) throw error;
        var ports = new List<(int From, int To)>();
        int Port(string part) => part.Length <= 5 && int.TryParse(part, NumberStyles.None,
            CultureInfo.InvariantCulture, out var number) && number is > 0 and <= 65535 ? number : throw error;
        foreach (var token in text.Split(',', StringSplitOptions.TrimEntries))
        {
            var pair = token.Split('-', StringSplitOptions.TrimEntries);
            if (pair.Length > 2) throw error;
            int from = Port(pair[0]), to = Port(pair[^1]);
            if (from > to) throw error;
            ports.Add((from, to));
        }
        var merged = new List<(int From, int To)>();
        foreach (var pair in ports.OrderBy(p => p.From))
        {
            if (merged.Count > 0 && pair.From <= merged[^1].To + 1)
                merged[^1] = (merged[^1].From, Math.Max(pair.To, merged[^1].To));
            else
                merged.Add(pair);
        }
        return string.Join(',', merged.Select(p => p.From == p.To ? $"{p.From}" : $"{p.From}-{p.To}"));
    }

    internal static GameFilter Parse(byte[]? data)
    {
        var mode = GameFilterMode.Disabled;
        string tcp = DefaultRange, udp = DefaultRange;
        if (data is null) return new(mode);
        foreach (var line in Encoding.UTF8.GetString(data).TrimStart('\uFEFF')
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var field = line.ToLowerInvariant().Split('=', 2);
            switch (field)
            {
                case ["tcp", var value]: tcp = NormalizePorts(value, "TCP"); break;
                case ["udp", var value]: udp = NormalizePorts(value, "UDP"); break;
                default:
                    mode = (field.Length == 2 && field[0] != "mode" ? "" : field[^1]) switch
                    {
                        "tcp" => GameFilterMode.Tcp,
                        "udp" => GameFilterMode.Udp,
                        "all" => GameFilterMode.Both,
                        "disabled" => GameFilterMode.Disabled,
                        _ => throw new InvalidDataException("Неизвестный формат game_filter.enabled. Проверьте файл в папке utils.")
                    };
                    break;
            }
        }
        return new(mode, tcp, udp);
    }

    internal byte[] Encode()
    {
        var mode = Mode switch
        {
            GameFilterMode.Disabled => "disabled",
            GameFilterMode.Tcp => "tcp",
            GameFilterMode.Udp => "udp",
            GameFilterMode.Both => "all",
            _ => throw new InvalidDataException("Выберите режим Game Filter.")
        };
        return Encoding.ASCII.GetBytes($"mode={mode}\r\ntcp={NormalizePorts(Tcp, "TCP")}\r\nudp={NormalizePorts(Udp, "UDP")}\r\n");
    }
}

public sealed record FilterSnapshot(string Directory, GameFilter Game, IpSetMode IpSet, int SolutionIps,
    bool SupportsGame, bool SupportsIpSet, bool CanRestoreList, string Revision);

// Flowseal 2.0.0 uses a flag for ports but represents IPSet modes by the contents of a real list.
// Use the same lock, guarded writes and undo journal as the solution editor.
public sealed class FlowsealFilters(string dataDirectory)
{
    internal const string Backup = ManagedList.IpSetName + ".backup";
    private const string Active = ManagedList.IpSetName;
    private const int FlagLimit = 4096;
    private static readonly byte[] Disabled = Encoding.ASCII.GetBytes(ManagedList.DisabledIp + "/32\r\n");
    private sealed record State(FilterSnapshot Settings, string FlagPath, byte[]? Flag, ManagedList Current, byte[]? BackupBytes);

    public Task<FilterSnapshot> ReadAsync(ZapretInstallation installation) =>
        Task.Run(() => Load(installation, new ListTransaction(dataDirectory, installation.Directory)).Settings);

    public Task<FilterSnapshot> SaveAsync(ZapretInstallation installation, FilterSnapshot expected,
        GameFilter game, IpSetMode mode) => Task.Run(() =>
    {
        var tx = new ListTransaction(dataDirectory, installation.Directory);
        using var lease = tx.Lock();
        var state = Load(installation, tx);
        if (state.Settings != expected)
            throw new InvalidOperationException("Настройки изменились. Обновите статус и проверьте фильтры.");
        if (ListTransaction.Interrupted(tx.Load().State))
            throw new InvalidOperationException("Сначала восстановите списки в разделе «Мои решения».");
        var changes = new List<ListEdit>();
        if (expected.IpSet != mode)
        {
            if (!expected.SupportsIpSet) throw new InvalidOperationException("Эта сборка не поддерживает переключение IPSet.");
            var current = state.Current;
            byte[] next;
            if (mode == IpSetMode.List)
            {
                if (!expected.CanRestoreList)
                    throw new InvalidOperationException("Нет пригодной копии ipset-all.txt.backup. Обновите список IP в меню сборки.");
                // Never reactivate an old solution block which another tool may have parked in the backup.
                var manual = ManagedList.Read(Active, state.BackupBytes).Manual!;
                var source = ManagedList.Read(Active, manual);
                var existing = Networks(source.ManualText!, strict: true).ToHashSet(StringComparer.OrdinalIgnoreCase);
                next = source.WithEntries(Active, current.Owned.Where(ip => !existing.Contains(ip)).ToArray())!;
            }
            else if (mode is IpSetMode.Disabled or IpSetMode.Any ||
                mode == IpSetMode.Solutions && current.Owned.Length > 0)
            {
                if (expected.IpSet == IpSetMode.List && ListTransaction.Hash(current.Manual) != ListTransaction.Hash(state.BackupBytes))
                    changes.Add(new(Backup, state.BackupBytes, current.Manual));
                next = mode switch
                {
                    IpSetMode.Any => [],
                    IpSetMode.Solutions => ManagedList.Read(Active, Disabled).WithEntries(Active, current.Owned)!,
                    _ => Disabled
                };
            }
            else throw new InvalidOperationException("Режим «Только решения» появляется при установке решений с IP.");
            changes.Add(new(Active, current.Original, next));
        }
        byte[]? flag = null;
        if (game != expected.Game)
        {
            if (!expected.SupportsGame) throw new InvalidOperationException("Эта сборка не поддерживает настройку портов.");
            flag = game.Encode();
            ListTransaction.ReplaceChecked(state.FlagPath, state.Flag, flag, FlagLimit);
        }
        try
        {
            if (changes.Count != 0) tx.Commit(changes);
        }
        catch
        {
            if (flag is not null) ListTransaction.ReplaceChecked(state.FlagPath, flag, state.Flag, FlagLimit);
            throw;
        }
        return Load(installation, tx).Settings;
    });

    private static State Load(ZapretInstallation installation, ListTransaction tx)
    {
        if (!installation.IsValid) throw new InvalidOperationException("Сборка zapret недоступна.");
        var root = installation.Directory;
        var script = ListTransaction.Read(Path.Combine(root, "service.bat"), 256 * 1024);
        var service = Encoding.ASCII.GetString(script ?? []);
        var flagPath = Path.Combine(root, "utils", "game_filter.enabled");
        bool ports = service.Contains(":save_game_filter_settings", StringComparison.OrdinalIgnoreCase)
            && service.Contains(@"utils\game_filter.enabled", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(Path.Combine(root, "utils"));
        var flag = ports ? ListTransaction.Read(flagPath, FlagLimit) : null;
        var active = ListTransaction.Read(tx.ListPath(Active));
        var backup = ListTransaction.Read(tx.ListPath(Backup));
        var current = ManagedList.Read(Active, active);
        var mode = GetMode(current);
        var supportsIps = mode is not null && service.Contains(":ipset_switch", StringComparison.OrdinalIgnoreCase);
        bool canRestore = false;
        if (backup is not null)
        {
            try { canRestore = GetMode(ManagedList.Read(Active, backup)) == IpSetMode.List; }
            catch (InvalidDataException) { /* An unusable backup is never activated. */ }
        }
        var revision = string.Join('|', new[] { script, flag, active, backup }.Select(ListTransaction.Hash));
        return new(new(root, GameFilter.Parse(flag), mode ?? IpSetMode.Disabled, current.Owned.Length,
            ports, supportsIps, canRestore, revision), flagPath, flag, current, backup);
    }

    private static IpSetMode? GetMode(ManagedList list)
    {
        if (list.Original is null) return null;
        if (list.Original.Length == 0) return IpSetMode.Any;
        if (list.RestoresDisabledIpSet) return IpSetMode.Solutions;
        if (list.ManualText is not { } text) return null;
        if (ManagedList.IsDisabledIpSet(text)) return IpSetMode.Disabled;
        if (text.Contains(ManagedList.DisabledIp + "/32", StringComparison.Ordinal)) return null;
        return Networks(text).Any() ? IpSetMode.List : null;
    }

    private static IEnumerable<string> Networks(string text, bool strict = false)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var data = line.Trim();
            if (data.Length == 0 || data[0] is '#' or ';' or '/') continue;
            var token = data.Split([' ', '\t'], 2)[0];
            if (ProfileValidation.NormalizeNetwork(token) is { } ip && ip != ManagedList.DisabledIp)
                yield return ip;
            else if (strict)
                throw new InvalidDataException("В резервном списке IP есть некорректный адрес. Проверьте ipset-all.txt.backup.");
        }
    }
}
