using System.IO.Compression;
using System.Security.Cryptography;
using Zapretiks.Core;

namespace Zapretiks.Infrastructure;

public sealed class BundledFlowseal(string dataDirectory, FlowsealInspector inspector)
{
    public const string Version = "2.0.0";
    private const string ArchiveRoot = "zapret-discord-youtube-" + Version;
    private const string ArchiveSha256 = "D684DD566FF286A4C4FC5615E06455058859F01E98142E2853468A9509AC3D70";
    public string InstallDirectory { get; } = Path.Combine(Path.GetFullPath(dataDirectory), "Flowseal", ArchiveRoot);

    public async Task<ZapretInstallation> PrepareAsync(CancellationToken cancellationToken = default)
    {
        var installation = await inspector.InspectAsync(InstallDirectory, cancellationToken).ConfigureAwait(false);
        if (installation.IsValid)
            return installation;

        await Task.Run(() => Unpack(cancellationToken), cancellationToken).ConfigureAwait(false);
        return await inspector.InspectAsync(InstallDirectory, cancellationToken).ConfigureAwait(false);
    }

    public static bool IsStockStrategy(string directory, string file)
    {
        if (!ProfileValidation.IsStrategyFileName(file)) return false;
        using var source = typeof(BundledFlowseal).Assembly.GetManifestResourceStream("Zapretiks.Flowseal." + Version + ".zip");
        if (source is null) return false;
        using var archive = new ZipArchive(source);
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName, ArchiveRoot + "/" + file, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return false;
        using var embedded = entry.Open();
        var local = ListTransaction.Read(Path.Combine(directory, file), 256 * 1024);
        return local is not null && SHA256.HashData(local).AsSpan().SequenceEqual(SHA256.HashData(embedded));
    }

    private void Unpack(CancellationToken cancellationToken)
    {
        using var source = typeof(BundledFlowseal).Assembly.GetManifestResourceStream("Zapretiks.Flowseal." + Version + ".zip")
            ?? throw new InvalidDataException("В приложении отсутствует архив встроенной сборки zapret.");
        if (Convert.ToHexString(SHA256.HashData(source)) != ArchiveSha256)
            throw new InvalidDataException("Архив встроенной сборки zapret повреждён.");
        source.Position = 0;

        var parent = Path.GetDirectoryName(InstallDirectory)!;
        var staging = Directory.CreateDirectory(Path.Combine(parent, $".unpack-{Guid.NewGuid():N}")).FullName;
        try
        {
            using var archive = new ZipArchive(source);
            archive.ExtractToDirectory(staging);
            cancellationToken.ThrowIfCancellationRequested();
            var extracted = Path.Combine(staging, ArchiveRoot);
            try
            {
                Directory.Move(extracted, InstallDirectory);
            }
            catch (IOException) when (Directory.Exists(InstallDirectory))
            {
                // Another instance may have finished, or this copy may need a missing file restored.
                foreach (var file in Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var destination = Path.Combine(InstallDirectory, Path.GetRelativePath(extracted, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (File.Exists(destination))
                        continue;
                    try { File.Move(file, destination); }
                    catch (IOException) when (File.Exists(destination)) { }
                }
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
