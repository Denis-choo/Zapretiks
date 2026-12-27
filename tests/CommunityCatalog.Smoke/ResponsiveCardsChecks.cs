using System.Windows;
using System.Windows.Controls;
using Zapretiks.App.Views;

internal static partial class Program
{
    private static void CheckResponsiveCards()
    {
        var previews = new FeaturedCardPanel { Rows = 1 };
        var catalog = new CatalogCardPanel();
        for (var i = 0; i < 4; i++)
        {
            previews.Children.Add(new Border());
            catalog.Children.Add(new Border());
        }

        foreach (var (width, height, count) in new[] { (710, 84, 2), (980, 178, 3), (1350, 210, 4), (710, 84, 2) })
        {
            previews.Measure(new Size(width, height));
            previews.Arrange(new Rect(0, 0, width, height));
            for (var i = 0; i < 4; i++)
            {
                var card = previews.Children[i];
                Check(i < count
                    ? card.Visibility == Visibility.Visible && Math.Abs(card.RenderSize.Width - (double)width / count) < 1
                    : card.Visibility == Visibility.Collapsed, "При изменении окна нарушился ряд карточек обзора.");
            }
        }

        catalog.Measure(new Size(1400, double.PositiveInfinity));
        Check(catalog.Columns == 4, "Справа от четырёх решений оставлено место под пустую колонку.");
        catalog.Children.RemoveRange(1, 3);
        catalog.Measure(new Size(1400, double.PositiveInfinity));
        Check(catalog.Columns >= 4, "Единственная карточка растянулась на ширину каталога.");
        Console.WriteLine("PASS Адаптивный ряд на обзоре и ширина карточек каталога.");
    }
}
