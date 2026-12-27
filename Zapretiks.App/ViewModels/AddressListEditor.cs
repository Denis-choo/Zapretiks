using System.IO;
using System.Text;
using System.Windows.Input;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

// Both panes accept the same input. The preview and the saved profile use the same parsed addresses.
internal sealed class AddressListEditor : ViewModel
{
    private const int MaxChars = 131072;
    private readonly Action changed;
    private readonly DesktopDialogs? dialogs;
    private string text = "";
    private string? parseError, importError;
    private int duplicates;
    private bool importing;

    public AddressListEditor(string title, bool exclude, DesktopDialogs? dialogs, Action changed)
    {
        Title = title;
        IsExclusion = exclude;
        this.changed = changed;
        this.dialogs = dialogs;
        CleanCommand = new UiCommand(_ =>
        {
            Text = string.Join(Environment.NewLine, Domains.Concat(Networks));
            return Task.CompletedTask;
        }, Fail, _ => !importing && parseError is null && Domains.Length + Networks.Length > 0);
        ImportCommand = new UiCommand(ImportAsync, Fail, _ => !importing && dialogs is not null);
    }

    public string Title { get; }
    public bool IsExclusion { get; }
    public ICommand CleanCommand { get; }
    public ICommand ImportCommand { get; }
    public string[] Domains { get; private set; } = [];
    public string[] Networks { get; private set; } = [];
    public int UrlCount { get; private set; }
    public string? Error => importError ?? parseError;
    public bool Importing => importing;
    public string Summary => $"Доменов {Domains.Length}, IP и подсетей {Networks.Length}" +
        (duplicates > 0 ? $", повторов {duplicates}" : "");
    public string Text
    {
        get => text;
        set
        {
            if (!Set(ref text, value)) return;
            importError = parseError = null;
            var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var networks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            duplicates = UrlCount = 0;
            try
            {
                if (text.Length > MaxChars) throw new InvalidDataException("Список слишком большой.");
                using var reader = new StringReader(text);
                int lineNo = 0;
                while (reader.ReadLine() is { } line)
                {
                    lineNo++;
                    var row = line.Split('#', 2)[0].Trim().TrimStart('\uFEFF');
                    if (row.Length == 0 || row.StartsWith(';') || row.StartsWith("//")) continue;
                    // A hosts entry maps one or more names to a local address, not an IP to add.
                    var tokens = row.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length > 1 && tokens[0] is "0.0.0.0" or "127.0.0.1" or "::1")
                        tokens = tokens[1..];
                    foreach (var token in tokens)
                    {
                        if (token.Contains("://", StringComparison.Ordinal))
                        {
                            if (!Uri.TryCreate(token, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                                || string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0)
                                throw BadLine(lineNo);
                            try { Add(uri.IdnHost.Trim('[', ']'), lineNo); }
                            catch (UriFormatException) { throw BadLine(lineNo); }
                            UrlCount++;
                        }
                        else
                        {
                            foreach (var entry in token.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
                                Add(entry, lineNo);
                        }
                    }
                }
            }
            catch (InvalidDataException ex) { parseError = ex.Message; }
            Domains = domains.ToArray();
            Networks = networks.ToArray();
            Raise(nameof(Error));
            Raise(nameof(Summary));
            changed();
            CommandManager.InvalidateRequerySuggested();

            void Add(string value, int lineNo)
            {
                if (ProfileValidation.NormalizeDomain(value) is { } domain)
                {
                    if (!domains.Add(domain)) duplicates++;
                }
                else if (ProfileValidation.NormalizeNetwork(value) is { } ip)
                {
                    if (!IsExclusion && ip == "203.0.113.113")
                        throw new InvalidDataException($"В строке {lineNo} указан IP, зарезервированный для отключения IPSet.");
                    if (!networks.Add(ip)) duplicates++;
                }
                else throw BadLine(lineNo);
                if (domains.Count > 512 || networks.Count > 512)
                    throw new InvalidDataException("В каждом списке допустимо до 512 доменов и 512 IP или подсетей.");
            }
        }
    }

    private static InvalidDataException BadLine(int number) =>
        new($"В строке {number} укажите домен, ссылку http(s), IP или подсеть.");

    public void Validate()
    {
        if (parseError is not null) throw new InvalidDataException($"«{Title}». {parseError}");
        if (importing) throw new InvalidOperationException("Дождитесь загрузки адресов.");
    }

    private async Task ImportAsync(object? parameter)
    {
        if (dialogs?.ChooseAddressFile() is not { } path) return;
        await AppendFileAsync(path);
    }

    internal async Task AppendFileAsync(string path)
    {
        importing = true;
        Raise(nameof(Importing));
        changed();
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (file.Length > MaxChars * 4) throw new InvalidDataException("Файл слишком большой. Выберите список до 512 КБ.");
            using var reader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var content = (await reader.ReadToEndAsync()).Trim();
            var combined = text.Length == 0 ? content : text.TrimEnd() + Environment.NewLine + content;
            if (content.Length == 0 || combined.Length > MaxChars)
                throw new InvalidDataException("Пустой или слишком длинный список.");
            Text = combined;
        }
        finally
        {
            importing = false;
            Raise(nameof(Importing));
            changed();
        }
    }

    private void Fail(Exception error)
    {
        importError = error switch
        {
            InvalidDataException => error.Message,
            DecoderFallbackException => "Сохраните список в кодировке UTF-8.",
            _ => "Не удалось прочитать список адресов."
        };
        Raise(nameof(Error));
    }
}
