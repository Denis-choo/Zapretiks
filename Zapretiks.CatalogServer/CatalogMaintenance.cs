using System.Text.Json;

namespace Zapretiks.CatalogServer;

internal static class CatalogMaintenance
{
    internal static int Run(string[] args)
    {
        string directory, file;
        switch (args)
        {
            case [_, "--data-dir", var dir, "--file", var path]: (directory, file) = (dir, path); break;
            case [_, "--file", var path, "--data-dir", var dir]: (directory, file) = (dir, path); break;
            default:
                Console.Error.WriteLine("Использование: backup|restore --data-dir ПАПКА --file ФАЙЛ");
                return 2;
        }

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            ArgumentException.ThrowIfNullOrWhiteSpace(file);
            directory = Path.GetFullPath(directory);
            file = Path.GetFullPath(file);
            var store = Path.Combine(directory, CatalogSnapshot.FileName);
            var name = Path.GetFileName(file);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (name.Length == 0 || file.Equals(store, comparison) || name.Equals(CatalogSnapshot.LockName, comparison) ||
                name.Equals(CatalogSnapshot.FileName + ".tmp", comparison))
                throw new InvalidDataException("Укажите отдельный файл резервной копии.");
            if (args[0] == "backup")
            {
                using var source = CatalogSnapshot.OpenRead(store);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var copy = new StagedCopy(source, Path.GetDirectoryName(file)!, validate: true);
                File.Move(copy.Path, file, overwrite: false);
                Console.WriteLine($"Резервная копия сохранена: {file}");
            }
            else
            {
                Restore(directory, file, store);
            }
            return 0;
        }
        catch (JsonException)
        {
            Console.Error.WriteLine("Файл содержит повреждённый JSON или неподдерживаемые поля каталога.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(error.Message);
        }
        return 1;
    }

    private static void Restore(string directory, string file, string store)
    {
        using var source = CatalogSnapshot.OpenRead(file);
        Directory.CreateDirectory(directory);
        using var handle = LockForRestore(directory);
        using var copy = new StagedCopy(source, directory, validate: true);
        var existing = File.Exists(store);
        if (existing)
        {
            var rescue = Path.Combine(directory, $"catalog.before-restore-{Guid.NewGuid():N}.json");
            using var previous = CatalogSnapshot.OpenRead(store);
            // Preserve even a damaged original, byte for byte.
            using var saved = new StagedCopy(previous, directory, validate: false);
            File.Move(saved.Path, rescue, overwrite: false);
            Console.WriteLine($"Предыдущее состояние сохранено: {rescue}");
        }
        File.Move(copy.Path, store, overwrite: existing);
        Console.WriteLine($"Каталог восстановлен: {store}");
    }

    private static FileStream LockForRestore(string directory)
    {
        try { return CatalogSnapshot.LockDirectory(directory); }
        catch (IOException error)
        {
            throw new IOException("Не удалось заблокировать каталог для восстановления. Остановите использующий его сервер и проверьте доступ к папке.", error);
        }
    }

    private sealed class StagedCopy : IDisposable
    {
        internal string Path { get; }

        internal StagedCopy(FileStream source, string directory, bool validate)
        {
            if (validate && source.Length > CatalogStore.MaxStoreBytes)
                throw new InvalidDataException("Хранилище каталога превышает лимит размера.");
            Path = System.IO.Path.Combine(directory, $".zapretiks-copy-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var destination = new FileStream(Path, options);
            try
            {
                using (destination)
                {
                    source.CopyTo(destination);
                    destination.Flush(flushToDisk: true);
                }
                if (validate)
                    CatalogSnapshot.Read(Path);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose() => File.Delete(Path);
    }
}
