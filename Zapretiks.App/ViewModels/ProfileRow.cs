using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Zapretiks.Core;

namespace Zapretiks.App.ViewModels;

internal sealed record ProfileRow(SolutionProfile Profile, bool IsInstalled, bool IsEnabled = false)
{
    private static readonly Lazy<ResourceDictionary> DemoMarks = new(() => new ResourceDictionary
    {
        Source = new Uri("/Zapretiks.App;component/Resources/CatalogMarks.xaml", UriKind.Relative)
    });

    public static bool SameEdition(SolutionProfile a, SolutionProfile b) =>
        a.Version == b.Version && a.Description == b.Description && a.Name == b.Name && a.Category == b.Category &&
        a.CompatibilityNotes == b.CompatibilityNotes && a.CoverImage == b.CoverImage &&
        a.IncludeDomains.SequenceEqual(b.IncludeDomains) && a.ExcludeDomains.SequenceEqual(b.ExcludeDomains) &&
        a.IncludeNetworks.SequenceEqual(b.IncludeNetworks) && a.ExcludeNetworks.SequenceEqual(b.ExcludeNetworks) &&
        a.CompatibleStrategies.SequenceEqual(b.CompatibleStrategies);

    public string Id => Profile.Id;
    public bool SharesLocalId { get; init; }
    public string Title => Profile.Name;
    public string Description => Profile.Description;
    public CatalogPublicationInfo? Publication { get; init; }
    public string Author => Publication?.Author ?? Profile.Author;
    public bool IsProjectAuthor => Publication?.IsProjectAuthor == true;
    public DateTimeOffset PublicationDate => Publication?.PublishedAt ?? new DateTimeOffset(Profile.UpdatedAt.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    public string PublicationDateLabel => PublicationDate.ToLocalTime().ToString("d MMMM yyyy");
    public DateTimeOffset CreationDate => Publication?.CreatedAt ?? PublicationDate;
    public string CreatedLabel => CreationDate.ToLocalTime().ToString("d MMMM yyyy");
    public bool WasUpdated => PublicationDate > CreationDate;
    public string CardDate => (WasUpdated ? "Обновлено " : "") + PublicationDateLabel;
    public int DomainCount => Profile.IncludeDomains.Length + Profile.ExcludeDomains.Length;
    public int NetworkCount => Profile.IncludeNetworks.Length + Profile.ExcludeNetworks.Length;
    public bool HasDomains => !IsDemo && DomainCount > 0;
    public bool HasNetworks => !IsDemo && NetworkCount > 0;
    public string Version => Profile.Version;
    public string CategoryLabel => Profile.Category == ProfileCategory.Games ? "Игры" : "Сервисы";
    public string SourceLabel => Profile.Source;
    public bool IsDemo => Profile.IsDemo;
    public bool IsReference => IsDemo && Profile.ReportUrl is not null;
    public bool IsCommunityPublication => Profile.Source == CommunityPublication.Source;
    public string OriginLabel => IsProjectAuthor ? "От автора" : IsReference ? "Обсуждение" : IsDemo ? "Демо"
        : IsCommunityPublication ? "Сообщество" : "";
    public string ReferenceDateLabel => Profile.UpdatedAt.ToString("d MMMM yyyy");
    public string ReferenceNote => Profile.CompatibilityNotes;
    public string CoverMark => ReferenceMark ?? string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => StringInfo.GetNextTextElement(word).ToUpperInvariant()));
    private string? ReferenceMark => Id switch
    {
        "report-ea-app" => "EA",
        "report-rockstar" => "RG",
        "report-ubisoft" => "UC",
        "report-battlefield" => "BF",
        "report-epic" => "EG",
        "report-riot" => "RC",
        _ => null
    };
    public ImageSource? Cover => (ImageSource?)SolutionCover.Decode(Profile.CoverImage)
        ?? (IsDemo && !IsReference ? DemoMarks.Value[Id] as ImageSource : null);
    public bool HasWideCover => Cover is { Width: > 0, Height: > 0 } cover && cover.Width / cover.Height >= 1.5;
    public Brush? CoverBackground => IsDemo && !IsReference ? DemoMarks.Value[Id + ".surface"] as Brush : null;
    public string VerificationLabel => IsReference ? "Обсуждение" : IsDemo ? "Демо" : Profile.IsVerified ? "Проверено"
        : IsCommunityPublication ? "Одобрено к публикации" : "Без проверки";
    public string ExampleExplanation => "Учебное решение. Его адреса используются только в примере.";
    public bool HasCompatibilityNotes => !IsDemo && !string.IsNullOrWhiteSpace(Profile.CompatibilityNotes);
    public string UpdatedLabel => Profile.UpdatedAt.ToString("d MMMM yyyy");
    public string FirstAddress => Profile.IncludeDomains.FirstOrDefault() ?? Profile.IncludeNetworks.FirstOrDefault()
        ?? Profile.ExcludeDomains.FirstOrDefault() ?? Profile.ExcludeNetworks.FirstOrDefault() ?? Description;
    public string ToggleLabel => IsEnabled ? "Снять выбор" : "Выбрать для установки";
    public string StateLabel => IsReference ? "Обсуждение" : IsDemo
        ? "Учебное решение"
        : IsEnabled ? "Выбрано для установки" : "Сохранено в библиотеке";
    public IReadOnlyList<ProfileEntryGroup> EntryGroups
    {
        get
        {
            var sections = new[]
            {
                new ProfileEntryGroup("Домены", Profile.IncludeDomains),
                new ProfileEntryGroup("Исключения доменов", Profile.ExcludeDomains),
                new ProfileEntryGroup("IP и подсети", Profile.IncludeNetworks),
                new ProfileEntryGroup("Исключения IP", Profile.ExcludeNetworks),
                new ProfileEntryGroup("Совместимые стратегии", Profile.CompatibleStrategies)
            };
            return sections.Where(section => section.Values.Length > 0).ToArray();
        }
    }
}

internal sealed record ProfileEntryGroup(string Label, string[] Values)
{
    public string Lines => string.Join(Environment.NewLine, Values);
}
