using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

[SupportedOSPlatform("windows")]
internal static class LoginLocation
{
    internal static string UserId
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!.Value;
        }
    }

    internal static string TaskName => $"Zapretiks.Login.{UserId}";
    internal static string PipeName
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return $"{TaskName}.{self.SessionId}";
        }
    }
    internal static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), TaskName);
    internal static string Executable => Path.Combine(DirectoryPath, "Zapretiks.Login.exe");
}

// Read the fixed command templates shipped in the protected copy of Flowseal 2.0.0.
// Only normalized port ranges and a choice between stock presets come from the client.
// Do not interpret a batch script, inherit its commands or accept an arbitrary executable.
internal static class BundledStartup
{
    internal static string Arguments(ZapretInstallation installation, string strategy, LoginInputs input)
    {
        if (!installation.IsValid || installation.EngineFileName != FlowsealInspector.Zapret2Engine ||
            !ProfileValidation.IsStrategyFileName(strategy) ||
            !installation.Strategies.Any(s => s.FileName.Equals(strategy, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Выберите стратегию встроенной сборки.");

        var (game, mode) = input.Validate();
        var tcp = game.Mode is GameFilterMode.Tcp or GameFilterMode.Both ? game.Tcp : "12";
        var udp = game.Mode is GameFilterMode.Udp or GameFilterMode.Both ? game.Udp : "12";
        var source = File.ReadAllText(Path.Combine(installation.Directory, strategy)).ReplaceLineEndings("\n");
        const string prefix = "start \"zapret: %~n0\" /min \"%BIN%winws2.exe\" ";
        int offset = source.IndexOf(prefix, StringComparison.Ordinal);
        if (offset < 0) throw Unsupported();

        var options = "";
        var profile = "";
        if (mode != "disabled")
        {
            var service = File.ReadAllLines(Path.Combine(installation.Directory, "service.bat"));
            var preset = service.SingleOrDefault(line => line.StartsWith($"call :youtube_ws_mode {mode} \"", StringComparison.Ordinal));
            var parts = preset?.Split('"') ?? throw Unsupported();
            if (parts.Length is not (3 or 5)) throw Unsupported();

            string Value(string key)
            {
                var head = $"set \"{key}=--";
                var line = service.SingleOrDefault(x => x.StartsWith(head, StringComparison.Ordinal) && x.EndsWith('"'));
                return line is not null ? line[(head.Length - 2)..^1] : throw Unsupported();
            }
            options = Value("YoutubeWSOptions") + (parts.Length == 5 ? " " + parts[3] : "");
            profile = Value("YoutubeWSProfile").Replace("%YoutubeWSActions%", parts[1]);
        }

        // Relative paths resolve from bin. No user-writable source path is placed in the command line.
        var arguments = source[(offset + prefix.Length)..].Replace("^\n", " ").Replace('\n', ' ').Trim()
            .Replace("%LISTS%", @"..\lists\").Replace("%LUA%", @"..\lua\")
            .Replace("%GameFilterTCP%", tcp).Replace("%GameFilterUDP%", udp)
            .Replace("%YoutubeWSOptions%", options).Replace("%YoutubeWSProfile%", profile);
        if (arguments.IndexOfAny(['%', '^', '\0']) >= 0 || !arguments.StartsWith("--", StringComparison.Ordinal) ||
            arguments.Length > 30000) throw Unsupported();
        return arguments;
    }

    private static InvalidDataException Unsupported() => new("Эта стратегия не поддерживает фоновый запуск.");
}
