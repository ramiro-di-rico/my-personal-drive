using System.Text.RegularExpressions;
using MyPersonalDrive.Services.Providers;
using Xunit;

namespace MyPersonalDrive.Tests.Views;

/// <summary>
/// The Settings page's account cards read each provider by its <b>position</b> in the catalog
/// (<c>AvailableProviders[2].AccountSummary</c>), so adding a provider in the middle silently shifts every card after it onto
/// the wrong account. This reads the markup and checks each card's name against the catalog entry its index points at.
/// </summary>
public class SettingsViewProviderCardsTests
{
    private static string SettingsMarkup()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MyPersonalDrive.sln")) && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "src", "MyPersonalDrive", "Views", "SettingsView.axaml"));
    }

    [Fact]
    public void EveryAccountCard_IsBoundToTheCatalogEntryWhoseNameItShows()
    {
        var cards = Regex.Matches(SettingsMarkup(), """Classes="label" Text="(?<name>[^"]+)" />\s*<TextBlock[^>]*AvailableProviders\[(?<index>\d+)\]\.AccountSummary""");
        var catalog = new ProviderCatalog().Available;

        Assert.Equal(catalog.Count, cards.Count);
        foreach (Match card in cards)
        {
            var index = int.Parse(card.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(catalog[index].DisplayName, card.Groups["name"].Value);
        }
    }

    [Fact]
    public void TheCardsAreInCatalogOrder_SoTheyReadTopToBottomAsTheSidebarDoes()
    {
        var indexes = Regex.Matches(SettingsMarkup(), """AvailableProviders\[(?<index>\d+)\]\.AccountSummary""")
            .Select(m => int.Parse(m.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();

        Assert.Equal(Enumerable.Range(0, new ProviderCatalog().Available.Count), indexes);
    }

    [Fact]
    public void TheDropboxNoteAndAppKeyAreShownOnlyWhileDropboxIsActive_AndThereIsNoSecretField()
    {
        var markup = SettingsMarkup();

        Assert.Contains("IsVisible=\"{Binding IsDropboxActive}\"", markup);
        Assert.Contains("DropboxAppKey, Mode=TwoWay", markup);
        Assert.DoesNotContain("DropboxAppSecret", markup);
        Assert.DoesNotContain("DropboxClientSecret", markup);
    }
}
