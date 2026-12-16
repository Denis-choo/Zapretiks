using System.Windows;
using Microsoft.Win32;
using Zapretiks.Core;

namespace Zapretiks.App;

internal sealed class DesktopDialogs
{
    public bool ConfirmExternalStop(IReadOnlyList<ZapretProcessIdentity> targets)
    {
        var files = string.Join(Environment.NewLine, targets.Select(item => item.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase));
        var message = $"Остановить внешний zapret? Активные подключения могут прерваться.\n\n{files}";
        return MessageBox.Show(Application.Current.MainWindow, message, "Остановка внешнего zapret",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    public bool ConfirmPublicationRemoval(string title) => MessageBox.Show(Application.Current.MainWindow,
        $"Убрать «{title}» из публичного каталога?", "Удаление публикации",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    public string? ChooseFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку распакованной сборки zapret" };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    public string? ImportProfile()
    {
        var dialog = new OpenFileDialog { Title = "Импорт решения", Filter = "Решение JSON (*.json)|*.json" };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    public string? ExportProfile()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт решения",
            Filter = "Решение JSON (*.json)|*.json",
            DefaultExt = ".json",
            FileName = "zapretiks-solution.json"
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    public string? ChooseCover(string title = "Выберите обложку решения")
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "Изображения PNG и JPEG (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }
}
