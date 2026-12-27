using System.IO;
using System.Windows.Input;
using Zapretiks.Core;
using Zapretiks.Infrastructure;

namespace Zapretiks.App.ViewModels;

internal sealed record ModeChoice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

internal sealed class FilterViewModel : ViewModel
{
    private readonly Session session;
    private readonly FlowsealFilters service;
    private FilterSnapshot? saved;
    private GameFilterMode game;
    private IpSetMode ipSet;
    private string tcp = GameFilter.DefaultRange, udp = GameFilter.DefaultRange;
    private bool editingPorts, saving;
    private string? error;

    public FilterViewModel(Session session)
    {
        this.session = session;
        service = new(session.DataDirectory);
        SaveCommand = session.Command(SaveAsync, () => CanEdit && IsDirty && saved is not null);
        ResetCommand = session.Command(() => session.RunExclusiveAsync(() => ReloadAsync(discard: true)), () => !saving);
        PortsCommand = session.Action(() => EditingPorts = !EditingPorts);
        DefaultPortsCommand = session.Action(() => Tcp = Udp = GameFilter.DefaultRange);
        session.Changed += () =>
        {
            Raise(nameof(CanEdit));
            if (session.ManagedRun is null && session.RuntimeStatus.State == ZapretRuntimeState.NotRunning)
                RuntimeRestarted();
        };
    }

    private bool needsRestart;
    public string? RestartNotice => needsRestart ? "Перезапустите zapret, чтобы применить фильтры." : null;
    public void RuntimeRestarted()
    {
        needsRestart = false;
        Raise(nameof(RestartNotice));
    }

    public ICommand SaveCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand PortsCommand { get; }
    public ICommand DefaultPortsCommand { get; }
    public IReadOnlyList<ModeChoice<GameFilterMode>> GameModes { get; } =
    [
        new(GameFilterMode.Disabled, "Выключен"), new(GameFilterMode.Both, "TCP и UDP"),
        new(GameFilterMode.Udp, "Только UDP"), new(GameFilterMode.Tcp, "Только TCP")
    ];

    private static readonly ModeChoice<IpSetMode>[] StandardModes =
    [
        new(IpSetMode.Disabled, "Выключен"), new(IpSetMode.List, "По списку"), new(IpSetMode.Any, "Любой IP")
    ];
    public IReadOnlyList<ModeChoice<IpSetMode>> IpModes { get; private set; } = StandardModes;
    public bool SupportsGame => saved?.SupportsGame == true;
    public bool SupportsIpSet => saved?.SupportsIpSet == true;
    public bool IsAvailable => SupportsGame || SupportsIpSet || Error is not null;
    public bool CanEdit => session.CanSave && !session.IsRuntimeBusy && !saving;
    public GameFilterMode Game { get => game; set { if (Set(ref game, value)) Changed(); } }
    public IpSetMode IpSet { get => ipSet; set { if (Set(ref ipSet, value)) Changed(); } }
    public string Tcp { get => tcp; set { if (Set(ref tcp, value)) Changed(); } }
    public string Udp { get => udp; set { if (Set(ref udp, value)) Changed(); } }
    public bool EditingPorts { get => editingPorts; set { if (Set(ref editingPorts, value)) { Raise(nameof(PortLabel)); Raise(nameof(Hint)); } } }
    public string PortLabel => EditingPorts ? "Скрыть порты" : "Порты";
    public bool IsDirty => saved is not null &&
        (game != saved.Game.Mode || tcp != saved.Game.Tcp || udp != saved.Game.Udp || ipSet != saved.IpSet);
    public string? Error { get => error; private set { if (Set(ref error, value)) Raise(nameof(IsAvailable)); } }
    public string Hint
    {
        get
        {
            if (saved is null) return "";
            if (ipSet == IpSetMode.List && !saved.CanRestoreList && saved.IpSet != IpSetMode.List)
                return "Нет резервного списка IP. Обновите IPSet в меню сборки.";
            if (ipSet == IpSetMode.Any)
                return "Правила IPSet охватят все IP на портах стратегии." +
                    (saved.SolutionIps > 0 ? " Для возврата к IP решений примените их заново." : "");
            if (ipSet == IpSetMode.Solutions && saved.IpSet != ipSet)
                return $"Останутся только IP из установленных решений ({saved.SolutionIps}). Общий список сохранится в копии.";
            if (ipSet == IpSetMode.Disabled && saved.SolutionIps > 0)
                return "IP из решений отключатся. Чтобы вернуть их, примените решения заново.";
            if (game != GameFilterMode.Disabled && ipSet == IpSetMode.Disabled)
                return "Для игровых правил с IPSet нужен список IP или режим «Любой IP».";
            if (game == GameFilterMode.Disabled && EditingPorts)
                return "Для работы портов включите Game Filter.";
            return "";
        }
    }

    public string Recommendation
    {
        get
        {
            if (saved is null) return "";
            var rows = new List<string>();
            if (SupportsGame)
            {
                var ports = saved.Game.Mode switch
                {
                    GameFilterMode.Both => $"TCP {saved.Game.Tcp}, UDP {saved.Game.Udp}",
                    GameFilterMode.Tcp => $"TCP {saved.Game.Tcp}",
                    GameFilterMode.Udp => $"UDP {saved.Game.Udp}",
                    _ => "выключен"
                };
                rows.Add($"Game Filter ({ports})");
            }
            if (SupportsIpSet) rows.Add($"IPSet ({IpModes.First(x => x.Value == saved.IpSet).Label.ToLowerInvariant()})");
            return string.Join(Environment.NewLine, rows);
        }
    }

    private void Changed()
    {
        Error = null;
        Raise(nameof(IsDirty));
        Raise(nameof(Hint));
        CommandManager.InvalidateRequerySuggested();
    }

    private void Show(FilterSnapshot? state)
    {
        if (saved?.Directory != state?.Directory) RuntimeRestarted();
        saved = state;
        game = state?.Game.Mode ?? GameFilterMode.Disabled;
        tcp = state?.Game.Tcp ?? GameFilter.DefaultRange;
        udp = state?.Game.Udp ?? GameFilter.DefaultRange;
        ipSet = state?.IpSet ?? IpSetMode.Disabled;
        IpModes = state?.SolutionIps > 0
            ? [.. StandardModes, new(IpSetMode.Solutions, "Только решения")] : StandardModes;
        EditingPorts = false;
        Error = null;
        Raise(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    // Called under the session lock. A status poll must not wipe a user's unfinished port range.
    public async Task ReloadAsync(bool discard = false)
    {
        try
        {
            if (session.Installation is not { IsValid: true } installation) { Show(null); return; }
            var latest = await service.ReadAsync(installation);
            if (!discard && IsDirty && saved?.Directory == latest.Directory)
            {
                if (saved != latest) Error = "Списки изменились. Нажмите «Сбросить», чтобы загрузить настройки заново.";
                return;
            }
            Show(latest);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Show(null);
            Error = Friendly(ex);
        }
    }

    private async Task SaveAsync()
    {
        var expected = saved;
        if (expected is null || saving) return;
        saving = true;
        Raise(nameof(CanEdit));
        try
        {
            await session.RunExclusiveAsync(async () =>
            {
                if (session.Installation is not { IsValid: true } installation || expected != saved)
                    throw new InvalidOperationException("Изменилась папка zapret. Проверьте фильтры.");
                Show(await service.SaveAsync(installation, expected, new GameFilter(game, tcp, udp), ipSet));
                needsRestart = session.RuntimeStatus.State == ZapretRuntimeState.Running || session.ManagedRun is not null;
                Raise(nameof(RestartNotice));
                if (!needsRestart) session.Notify("Фильтры сохранены.", NotificationKind.Success);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = Friendly(ex);
        }
        finally
        {
            saving = false;
            Raise(nameof(CanEdit));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static string Friendly(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Нет доступа к файлам фильтров. Проверьте права на папку zapret.",
        IOException => "Не удалось открыть файлы фильтров. Проверьте папку zapret.",
        _ => ex.Message
    };
}
