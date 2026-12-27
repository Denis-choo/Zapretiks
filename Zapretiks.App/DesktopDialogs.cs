using System.Windows;
using Microsoft.Win32;
using Zapretiks.App.Views;
using Zapretiks.Core;

namespace Zapretiks.App;

internal sealed class DesktopDialogs
{
    public bool ConfirmExternalStop(IReadOnlyList<ZapretProcessIdentity> targets)
    {
        var files = string.Join(Environment.NewLine, targets.Select(item => item.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase));
        return ActionDialog.Present(new("Остановить внешний zapret?",
            "Активные подключения могут прерваться.", "Остановить", files));
    }

    public bool ConfirmPublicationRemoval(string title)
    {
        var shortTitle = title.Length <= 24 && title.IndexOfAny(['\n', '\r']) < 0;
        return ActionDialog.Present(new(
            shortTitle ? $"Убрать «{title}» из каталога?" : "Убрать решение из каталога?",
            "Установленные копии сохранятся.", "Убрать", shortTitle ? null : title));
    }

    public bool ConfirmCommentRemoval(SolutionComment post) => ActionDialog.Present(new(
        "Удалить комментарий?", "Ответы останутся в обсуждении.", "Удалить", post.Message));

    public static void ShowStartupError() => ActionDialog.Present(new(
        "Не удалось открыть Zapretiks", "Проверьте, есть ли значок Zapretiks в трее рядом с часами."));

    public string? ChooseFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку распакованной сборки zapret" };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    public string? ChooseAddressFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Добавить адреса из файла",
            Filter = "Список адресов (*.txt;*.list;*.hosts)|*.txt;*.list;*.hosts|Все файлы (*.*)|*.*"
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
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
