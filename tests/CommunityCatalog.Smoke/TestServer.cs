using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

internal sealed class TestServer(string assembly, string dataDirectory, IReadOnlyDictionary<string, string>? settings = null) : IDisposable
{
    private Process? process;
    public string AuthorKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string SecondAuthorKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string ModeratorKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string DataDirectory => dataDirectory;
    public Uri Address { get; private set; } = new("http://127.0.0.1:0");

    public async Task StartAsync()
    {
        var options = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = dataDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        options.ArgumentList.Add(assembly);
        options.ArgumentList.Add("--urls");
        options.ArgumentList.Add(Address.ToString());
        foreach (var key in options.Environment.Keys.Where(k => k.StartsWith("Catalog__", StringComparison.OrdinalIgnoreCase)).ToArray())
            options.Environment.Remove(key);
        options.Environment["Catalog__DataDirectory"] = dataDirectory;
        options.Environment["Catalog__ModeratorToken"] = ModeratorKey;
        options.Environment["Catalog__Authors__0__Name"] = "Автор проверки";
        options.Environment["Catalog__Authors__0__Token"] = AuthorKey;
        options.Environment["Catalog__Authors__1__Name"] = "Второй автор";
        options.Environment["Catalog__Authors__1__Token"] = SecondAuthorKey;
        options.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";
        if (settings is not null)
            foreach (var setting in settings)
                options.Environment[setting.Key] = setting.Value;
        Directory.CreateDirectory(dataDirectory);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        process = new Process { StartInfo = options, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            const string prefix = "Now listening on:";
            if (e.Data?.Trim() is { } line && line.StartsWith(prefix, StringComparison.Ordinal) &&
                Uri.TryCreate(line[prefix.Length..].Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback)
                ready.TrySetResult(uri);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
        process.Exited += (_, _) => ready.TrySetException(new IOException("Сервер завершился до запуска HTTP."));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Address = await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    public async Task CheckCommandAsync(string verb, string file, bool shouldSucceed)
    {
        var options = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[] { assembly, verb, "--data-dir", dataDirectory, "--file", file })
            options.ArgumentList.Add(argument);
        using var child = Process.Start(options) ?? throw new IOException("Не удалось запустить команду сервера.");
        var stderr = child.StandardError.ReadToEndAsync();
        var stdout = child.StandardOutput.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if ((child.ExitCode == 0) != shouldSucceed)
                throw new InvalidOperationException($"{verb}: код {child.ExitCode}. {await stderr} {await stdout}");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
        }
    }

    public void Dispose()
    {
        if (process is null) return;
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
        process.Dispose();
        process = null;
    }
}
