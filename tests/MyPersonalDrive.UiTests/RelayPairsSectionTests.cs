using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Transfer;
using MyPersonalDrive.ViewModels.Sync;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The Sync page's "Drive to drive" section (docs/archive/PLAN-CLOUD-TRANSFER.md T3c) in the real window:
/// it appears once a pair exists, and a row's text and buttons stay inside the page.
/// </summary>
public class RelayPairsSectionTests : UiTestBase
{
    private readonly string _dbFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.UiTests.Relay").FullName;

    private async Task<RelayPairsViewModel> PairsWithOneAsync()
    {
        var store = new RelayStateStore(Path.Combine(_dbFolder, "relay.db"));
        var pair = await store.AddPairAsync(new RelayPair(0, ProviderId.GoogleDrive, "/Photos/A rather long folder name to make the row work for it", ProviderId.Proton, "/my-files/Backup/Photos/A rather long folder name to make the row work for it"));
        await store.UpdateRunResultAsync(pair.Id, DateTimeOffset.UtcNow, SyncPairStatus.Error, "The destination folder is gone, or this account can no longer see it, so nothing was copied.");
        var scheduler = new RelayPairScheduler(store, new RelayPairRunner(store, new CloudFileRelay(new RelayStaging(_dbFolder))), _ => null, _ => true);
        var pairs = new RelayPairsViewModel(store, scheduler, id => id.ToString());
        await pairs.RefreshAsync();
        return pairs;
    }

    [AvaloniaTheory]
    [InlineData(WindowWidth)]
    [InlineData(960)]
    public async Task APair_Shows_WithItsTextAndButtonsInsideThePage(double width)
    {
        var (window, viewModel) = ShowReady(width: width);
        viewModel.SyncPanel.RelayPairs = await PairsWithOneAsync();
        await viewModel.ShowSyncCommand.ExecuteAsync();
        Pump(window, width, WindowHeight);

        var page = window.GetVisualDescendants().OfType<SyncPanelView>().Single();
        var source = page.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text?.StartsWith("GoogleDrive: /Photos", StringComparison.Ordinal) == true);
        Assert.True(source.IsEffectivelyVisible);

        var row = source.FindAncestorOfType<Grid>()!.FindAncestorOfType<Grid>()!;
        var buttons = row.GetVisualDescendants().OfType<Button>().ToList();
        Assert.Equal(3, buttons.Count);
        var pageRight = page.TranslatePoint(new Point(page.Bounds.Width, 0), window)!.Value.X;
        foreach (var control in buttons.Cast<Control>().Append(source))
        {
            Assert.True(control.IsEffectivelyVisible);
            var right = control.TranslatePoint(new Point(control.Bounds.Width, 0), window)!.Value.X;
            Assert.True(right <= pageRight + 0.5, $"{control.GetType().Name} ends at {right}, past the page's {pageRight} at width {width}.");
        }

        Assert.Contains(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Localizer.Instance.T(StringKeys.RelayPairs.Heading) && text.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task WithoutAnyPair_TheSectionIsHidden()
    {
        var (window, viewModel) = ShowReady();
        await viewModel.ShowSyncCommand.ExecuteAsync();
        Pump(window);

        var page = window.GetVisualDescendants().OfType<SyncPanelView>().Single();
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Localizer.Instance.T(StringKeys.RelayPairs.Heading) && text.IsEffectivelyVisible);
    }
}
