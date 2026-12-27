using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Zapretiks.Infrastructure;

namespace Zapretiks.App;

// HKCU\Run starts only the normal tray client. This task has no independent trigger, no saved
// password and no runtime arguments. It can start only the private, restricted login worker.
internal static class LoginTask
{
    internal const string SetupArgument = "--configure-login";
    private const int InteractiveToken = 3;
    private const int HighestAvailable = 1;
    private const int TaskActionExec = 0;
    private const int Create = 2, Update = 4, DontAddPrincipalAce = 16;
    private const int FileNotFound = unchecked((int)0x80070002);
    private const string Source = "Zapretiks.Login";
    private static string ClientFile => Path.Combine(LoginLocation.DirectoryPath, "client.txt");
    private static string Client => Path.Combine(AppContext.BaseDirectory, "Zapretiks.App.exe");

    internal static async Task ConfigureAsync(bool install)
    {
        if (!File.Exists(Client)) throw new InvalidOperationException("Не найден Zapretiks.App.exe.");
        var start = new ProcessStartInfo(Client)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { SetupArgument, install ? "install" : "remove", LoginLocation.UserId }
        };
        using var setup = await Task.Run(() => Process.Start(start))
            ?? throw new InvalidOperationException("Windows не открыла настройку автозапуска.");
        await setup.WaitForExitAsync();
        if (setup.ExitCode != 0)
            throw new InvalidOperationException(setup.ExitCode switch
            {
                2 => "Тихий запуск доступен для текущей учётной записи администратора Windows.",
                3 => "Не удалось подготовить компонент автозапуска. Остановите zapret и повторите попытку.",
                4 => "Имя задачи занято другой программой. Существующая задача не изменена.",
                _ => "Windows не разрешила настроить задачу. Проверьте Планировщик заданий."
            });
    }

    // Only the explicit setup path runs with elevation. Paths and the principal are never chosen by the caller.
    internal static int Setup(string[] args)
    {
        try
        {
            if (args is not [SetupArgument, "install" or "remove", var sid] ||
                !FlowsealRuntimeController.IsElevated || sid != LoginLocation.UserId ||
                !StringComparer.OrdinalIgnoreCase.Equals(Environment.ProcessPath, Client) ||
                !Environment.Is64BitProcess || !Environment.Is64BitOperatingSystem)
                return 2;
            dynamic service = Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic? existing = Find(folder);
            if (existing != null && !Owned(existing)) return 4;
            if (args[1] == "remove")
            {
                if (existing != null) folder.DeleteTask(LoginLocation.TaskName, 0);
                return 0;
            }

            try { InstallFiles(); }
            catch (Exception) { return 3; }
            dynamic definition = Definition(service);
            // The account can read/run this specific task. Modification stays with elevated administrators.
            var acl = $"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;{sid})";
            int flags = (existing == null ? Create : Update) | DontAddPrincipalAce;
            dynamic task = folder.RegisterTaskDefinition(LoginLocation.TaskName, definition, flags,
                sid, null, InteractiveToken, acl);
            return Ready(task) ? 0 : 1;
        }
        catch (Exception) { return 1; }
    }

    internal static bool IsInstalled()
    {
        try
        {
            dynamic? task = Find(Connect().GetFolder(@"\"));
            return task != null && Owned(task);
        }
        catch (Exception) { return false; }
    }

    internal static bool IsReady()
    {
        try
        {
            if (!MatchesInstallation()) return false;
            dynamic? task = Find(Connect().GetFolder(@"\"));
            return task != null && Ready(task);
        }
        catch (Exception) { return false; }
    }

    private static bool MatchesInstallation() =>
        File.Exists(LoginLocation.Executable) &&
        StringComparer.OrdinalIgnoreCase.Equals(File.ReadAllText(ClientFile), Client) &&
        FileVersionInfo.GetVersionInfo(Path.Combine(LoginLocation.DirectoryPath, "Zapretiks.Login.dll")).FileVersion ==
            "0.4.2.0"; // The separately installed worker retains its own version across UI releases.

    internal static void Run()
    {
        try
        {
            dynamic? task = Find(Connect().GetFolder(@"\"));
            if (task is not null && (bool)Ready(task) && MatchesInstallation())
            {
                // A just-stopped worker may still be releasing its job.
                for (int i = 0; i < 20 && task.State == 4; i++) Thread.Sleep(100);
                if (task.State != 4)
                {
                    task.Run(null);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException) { }
        throw new InvalidOperationException("Не удалось запустить фоновый компонент. Проверьте автозапуск в настройках.");
    }

    private static dynamic Connect()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service;
    }

    private static dynamic? Find(dynamic folder)
    {
        try { return folder.GetTask(LoginLocation.TaskName); }
        catch (COMException e) when (e.HResult == FileNotFound) { return null; }
        catch (FileNotFoundException) { return null; }
    }

    private static bool Owned(dynamic task)
    {
        dynamic definition = task.Definition;
        if (definition.RegistrationInfo.Source != Source || definition.Actions.Count != 1) return false;
        dynamic action = definition.Actions[1];
        return action.Type == TaskActionExec &&
            StringComparer.OrdinalIgnoreCase.Equals((string)action.Path, LoginLocation.Executable) &&
            string.IsNullOrEmpty((string?)action.Arguments);
    }

    private static bool Ready(dynamic task) =>
        Owned(task) && task.Enabled && task.Definition.Triggers.Count == 0 &&
        task.Definition.Principal.RunLevel == HighestAvailable &&
        task.Definition.Principal.LogonType == InteractiveToken;

    internal static dynamic Definition(dynamic service)
    {
        dynamic definition = service.NewTask(0);
        definition.RegistrationInfo.Source = Source;
        definition.RegistrationInfo.Description = "Запуск встроенного zapret по запросу клиента Zapretiks.";
        definition.Principal.UserId = LoginLocation.UserId;
        definition.Principal.LogonType = InteractiveToken;
        definition.Principal.RunLevel = HighestAvailable;
        dynamic settings = definition.Settings;
        settings.Enabled = true;
        settings.AllowDemandStart = true;
        settings.DisallowStartIfOnBatteries = false;
        settings.StopIfGoingOnBatteries = false;
        settings.ExecutionTimeLimit = "PT0S";
        settings.MultipleInstances = 2; // IgnoreNew
        dynamic action = definition.Actions.Create(TaskActionExec);
        action.Path = LoginLocation.Executable;
        action.WorkingDirectory = LoginLocation.DirectoryPath;
        return definition;
    }

    private static void InstallFiles()
    {
        var path = LoginLocation.DirectoryPath;
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        ListTransaction.EnsurePlainPath(path);
        var directory = new DirectoryInfo(path);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(true, false);
        void Grant(SecurityIdentifier user, FileSystemRights rights) =>
            security.AddAccessRule(new FileSystemAccessRule(user, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Grant(admins, FileSystemRights.FullControl);
        Grant(system, FileSystemRights.FullControl);
        Grant(new SecurityIdentifier(LoginLocation.UserId), FileSystemRights.ReadAndExecute);
        // Keep the creator's implicit WRITE_DAC permission off inherited files, even for user-owned children.
        Grant(new SecurityIdentifier("S-1-3-4"), FileSystemRights.ReadPermissions);
        if (!directory.Exists)
        {
            directory.Create(security);
            directory.SetAccessControl(security);
        }
        var actual = directory.GetAccessControl();
        static IEnumerable<string> Rules(DirectorySecurity acl) => acl
            .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => $"{rule.IdentityReference}:{rule.FileSystemRights}:{rule.AccessControlType}:" +
                $"{rule.InheritanceFlags}:{rule.PropagationFlags}:{rule.IsInherited}").Order(StringComparer.Ordinal);
        if (!actual.AreAccessRulesProtected || !admins.Equals(actual.GetOwner(typeof(SecurityIdentifier))) ||
            !Rules(actual).SequenceEqual(Rules(security)))
            throw new UnauthorizedAccessException();

        using var payload = typeof(LoginTask).Assembly.GetManifestResourceStream("Zapretiks.LoginWorker.zip")
            ?? throw new InvalidDataException();
        using var archive = new ZipArchive(payload);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName != entry.Name || entry.Name.IndexOfAny(['/', '\\', ':']) >= 0 ||
                Path.GetExtension(entry.Name) is not (".dll" or ".exe" or ".json")) throw new InvalidDataException();
            var target = Path.Combine(path, entry.Name);
            ListTransaction.EnsurePlainPath(target);
            if (File.Exists(target))
            {
                using var previous = File.OpenRead(target);
                using var source = entry.Open();
                if (previous.Length == entry.Length && SHA256.HashData(previous).AsSpan().SequenceEqual(SHA256.HashData(source)))
                    continue;
            }
            var temp = Path.Combine(path, $"{Guid.NewGuid():N}.tmp");
            try
            {
                entry.ExtractToFile(temp);
                File.Move(temp, target, true);
            }
            finally { File.Delete(temp); }
        }
        if (!File.Exists(LoginLocation.Executable)) throw new InvalidDataException();
        ListTransaction.EnsurePlainPath(ClientFile);
        File.WriteAllText(ClientFile, Client);
    }
}
