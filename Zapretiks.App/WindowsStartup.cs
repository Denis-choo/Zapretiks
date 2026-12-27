using System.IO;
using Microsoft.Win32;
using Zapretiks.Infrastructure;

namespace Zapretiks.App;

internal enum StartupState { Disabled, Enabled, OtherCopy, Unavailable, Legacy, Repair }

internal interface IStartupRegistration
{
    StartupState Read();
    Task SetEnabledAsync(bool enabled, bool bundled);
    bool CanRevoke => false;
    Task RevokeAsync() => Task.CompletedTask;
}

// This remains a normal, non-elevated tray application, even with quiet login enabled.
internal sealed class WindowsStartup : IStartupRegistration
{
    internal const string Argument = "--autostart";
    internal const string Quiet = "--quiet-login";
    private const string KeyName = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "Zapretiks";
    private const string AppName = "Zapretiks.App.exe";
    private readonly string executable = Path.Combine(AppContext.BaseDirectory, AppName);

    internal static string Command(string path) => $"\"{path}\" {Argument}";

    internal static string QuietCommand(string path) => $"{Command(path)} {Quiet}";

    internal static StartupState Identify(object? value, string path)
    {
        if (value is null) return StartupState.Disabled;
        if (value is not string command) return StartupState.Unavailable;
        if (string.Equals(command, QuietCommand(path), StringComparison.OrdinalIgnoreCase))
            return StartupState.Enabled;
        if (string.Equals(command, Command(path), StringComparison.OrdinalIgnoreCase))
            return StartupState.Legacy;
        if (command.EndsWith(" " + Quiet, StringComparison.OrdinalIgnoreCase))
            command = command[..^(Quiet.Length + 1)];
        // A portable release can be unpacked to another folder. Never replace an unrelated value.
        var suffix = $"\" {Argument}";
        if (command.StartsWith('"') && command.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
            command.Length > suffix.Length + 1)
        {
            var previous = command[1..^suffix.Length];
            if (!previous.Contains('"') && Path.IsPathFullyQualified(previous) &&
                string.Equals(Path.GetFileName(previous), AppName, StringComparison.OrdinalIgnoreCase))
                return StartupState.OtherCopy;
        }
        return StartupState.Unavailable;
    }

    private StartupState Read(RegistryKey? key) =>
        Identify(key?.GetValue(EntryName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), executable);

    public StartupState Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyName);
        var state = Read(key);
        return state == StartupState.Enabled && !LoginTask.IsReady() ? StartupState.Repair : state;
    }

    internal bool MatchesStartup(bool quiet)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyName);
        return Read(key) == (quiet ? StartupState.Enabled : StartupState.Legacy);
    }

    public bool CanRevoke => File.Exists(LoginLocation.Executable) && LoginTask.IsInstalled();

    public Task RevokeAsync() => LoginTask.ConfigureAsync(false);

    public async Task SetEnabledAsync(bool enabled, bool bundled)
    {
        if (enabled && !File.Exists(executable))
            throw new InvalidOperationException("Не найден Zapretiks.App.exe. Откройте программу из распакованной папки.");
        var command = bundled ? QuietCommand(executable) : Command(executable);
        if (enabled && command.Length > 260)
            throw new InvalidOperationException("Путь к Zapretiks слишком длинный для автозапуска. Выберите более короткий путь.");
        using var key = Registry.CurrentUser.CreateSubKey(KeyName, writable: true);
        if (Read(key) == StartupState.Unavailable)
            throw new InvalidOperationException("Запись автозапуска Zapretiks занята другой командой.");
        if (enabled)
        {
            if (bundled && !LoginTask.IsReady())
                await LoginTask.ConfigureAsync(true);
            // The user may have cancelled UAC, or the startup entry may have changed during setup.
            if (Read(key) == StartupState.Unavailable || bundled && !LoginTask.IsReady())
                throw new InvalidOperationException("Не удалось подтвердить настройку автозапуска.");
            key.SetValue(EntryName, command, RegistryValueKind.String);
        }
        else
            key.DeleteValue(EntryName, throwOnMissingValue: false);
    }
}
