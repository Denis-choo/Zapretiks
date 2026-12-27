using System.Drawing;
using System.Windows.Input;
using Zapretiks.App.ViewModels;
using Zapretiks.Core;
using Forms = System.Windows.Forms;

namespace Zapretiks.App;

internal sealed class TrayIcon : IDisposable
{
    private readonly Session session;
    private readonly Icon icon;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ContextMenuStrip menu = new() { ShowImageMargin = false };
    private readonly Forms.ToolStripMenuItem power;
    private readonly Forms.ToolStripMenuItem restart;
    private readonly Forms.ToolStripMenuItem quit;

    public TrayIcon(Session session, Action open, Action settings, Action exit)
    {
        this.session = session;
        using var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Zapretiks.App;component/Assets/Zapretiks.ico")).Stream;
        icon = new Icon(resource, Forms.SystemInformation.SmallIconSize);
        tray = new Forms.NotifyIcon { Icon = icon, ContextMenuStrip = menu };
        if (!Forms.SystemInformation.HighContrast)
        {
            menu.BackColor = Color.FromArgb(32, 27, 49);
            menu.ForeColor = Color.FromArgb(246, 243, 255);
            menu.Renderer = new MenuRenderer();
        }
        Add("Открыть Zapretiks", open);
        menu.Items.Add(new Forms.ToolStripSeparator());
        power = Add("Запустить zapret", () => Run(PowerCommand));
        restart = Add("Перезапустить zapret", () => Run(session.RestartCommand));
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add("Настройки", settings);
        quit = Add("Выйти из Zapretiks", exit);
        menu.Opening += (_, _) => UpdateMenu();
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
        tray.BalloonTipClicked += (_, _) => open();
        UpdateStatus();
        session.Changed += UpdateStatus;
    }

    public void Show() => tray.Visible = true;

    private Forms.ToolStripMenuItem Add(string caption, Action action)
    {
        var item = new Forms.ToolStripMenuItem(caption, null, (_, _) => action())
        {
            Padding = new Forms.Padding(7, 5, 12, 5)
        };
        menu.Items.Add(item);
        return item;
    }

    private ICommand PowerCommand => session.ManagedRun is null ? session.StartCommand : session.StopCommand;

    private static void Run(ICommand command)
    {
        if (command.CanExecute(null)) command.Execute(null);
    }

    private bool External => session.ManagedRun is null &&
        (session.RuntimeStatus.State == ZapretRuntimeState.Running || session.RuntimeStatus.OtherProcessCount > 0);

    private void UpdateMenu()
    {
        var managed = session.ManagedRun is not null;
        power.Text = managed ? "Остановить zapret" : External ? "Запущен отдельно" : "Запустить zapret";
        power.Enabled = !External && PowerCommand.CanExecute(null);
        restart.Available = managed;
        restart.Enabled = session.RestartCommand.CanExecute(null);
        quit.Text = managed ? "Остановить zapret и выйти" : "Выйти из Zapretiks";
    }

    private void UpdateStatus()
    {
        var status = session.RuntimeOperation ??
            (session.ManagedRun is { } run ? $"Запущен {run.StrategyFile}" :
                External ? "Запущен отдельно" : session.RuntimeStatus.State == ZapretRuntimeState.NotRunning
                    ? "Остановлен" : "Проверьте состояние zapret");
        var text = "Zapretiks\n" + status;
        tray.Text = text.Length <= 63 ? text : text[..62] + "…";
        if (menu.Visible) UpdateMenu();
    }

    public void Notify(string message, bool warning = false) =>
        tray.ShowBalloonTip(4000, "Zapretiks", message, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        session.Changed -= UpdateStatus;
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
        icon.Dispose();
    }

    private sealed class MenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var brush = new SolidBrush(Color.FromArgb(78, 55, 121));
                e.Graphics.FillRectangle(brush, 3, 0, e.Item.Width - 6, e.Item.Height);
            }
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? e.Item.ForeColor : Color.FromArgb(169, 160, 192);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Color.FromArgb(69, 58, 95));
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Color.FromArgb(69, 58, 95));
            e.Graphics.DrawLine(pen, 10, e.Item.Height / 2, e.Item.Width - 10, e.Item.Height / 2);
        }
    }
}
