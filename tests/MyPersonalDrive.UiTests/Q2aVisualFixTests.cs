using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels.Sync;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The three visual fixes of the Q2 sweep: the Sync page's status cell stays out from under the row's
/// actions at the smallest window, the file viewer covers the whole content area, and a row's name is
/// drawn with the text token rather than whatever the theme's foreground is.
/// </summary>
public class Q2aVisualFixTests : UiTestBase
{
    private sealed class CannedText : ITextFilePreviewLoader
    {
        public Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => Task.FromResult(new TextFilePreview(item.Path, item.Name, "hello", 1, 5, false, false, "UTF-8"));
    }

    /// <summary>
    /// At 960 and at 1280, every pair row's status label (and its detail line) ends at or before the left edge
    /// of the row's actions: a long "Up to date (11/30/2026 6:35 AM)" used to run underneath "Sync now".
    /// </summary>
    [AvaloniaTheory]
    [InlineData(960, 600)]
    [InlineData(1280, 800)]
    public async Task SyncRowStatus_NeverDrawsUnderTheActions(double width, double height)
    {
        var (window, viewModel) = ShowReady(width: width, height: height);

        var store = new SyncStateStore(Path.Combine(Path.GetTempPath(), $"mypersonaldrive-q2a-{Guid.NewGuid():N}.db"));
        var provider = new ProtonDriveProvider(new ProtonDriveService(new FakeCliExecutor()));
        var executor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var syncedAt = new DateTimeOffset(2026, 11, 30, 6, 35, 0, TimeSpan.FromHours(-3));
        SyncPair Pair(int id, bool paused, DateTimeOffset? last, SyncPairStatus status, string? error = null)
            => new(id, $"/my-files/Folder {id}", $"/home/demo/Some/Long/Folder/Name/{id}", SyncDirection.TwoWay,
                ConflictPolicy.Ask, true, paused, [], last, status, error);

        foreach (var pair in new[]
        {
            Pair(1, false, null, SyncPairStatus.Never),
            Pair(2, false, syncedAt, SyncPairStatus.Ok),
            Pair(3, true, syncedAt, SyncPairStatus.Ok),
            Pair(4, false, syncedAt, SyncPairStatus.PartialFailure, "2 actions failed with a rather long explanation of why"),
        })
        {
            viewModel.SyncPanel.Pairs.Add(new SyncPairViewModel(pair, executor, store, _ => { }, "user@proton.me"));
        }

        await viewModel.ShowSyncCommand.ExecuteAsync();
        Pump(window, width, height);

        var page = window.GetVisualDescendants().OfType<SyncPanelView>().Single();
        var rows = page.GetVisualDescendants().OfType<Grid>()
            .Where(grid => grid.ColumnDefinitions.Count == 4 && grid.Margin == new Thickness(16, 12))
            .ToList();
        Assert.Equal(4, rows.Count);

        foreach (var row in rows)
        {
            var status = CellIn(row, 2);
            var actions = CellIn(row, 3);
            var actionsLeft = BoundsIn(window, actions).Left;
            var labels = status.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text))
                .ToList();
            Assert.NotEmpty(labels);
            foreach (var label in labels)
            {
                var right = BoundsIn(window, label).Right;
                Assert.True(right <= actionsLeft + 0.5,
                    $"At {width:0} wide the status text '{label.Text}' ends at x={right:0.#}, under the actions that start at x={actionsLeft:0.#}.");
            }
        }
    }

    /// <summary>
    /// With the viewer open, its panel covers exactly the content grid (listing, local pane, inspector), and
    /// paints an opaque canvas, so none of the listing's edges or its selection bar shows around it. It keeps
    /// its own padding, so the content is not flush to the edge.
    /// </summary>
    [AvaloniaFact]
    public async Task Viewer_CoversTheWholeContentArea_WithAnOpaqueBackground()
    {
        var (window, viewModel) = ShowReady();
        viewModel.DisplayItems([RemoteItem("notes.md")]);
        viewModel.Preview.SetLoaders(new CannedText(), null, null);
        await viewModel.Preview.PreviewItemAsync(RemoteItem("notes.md"));
        Pump(window);

        Assert.True(viewModel.Preview.IsViewerVisible);
        var panel = window.GetVisualDescendants().OfType<FilePreviewPanel>().Single();
        Assert.True(panel.IsEffectivelyVisible);

        Assert.Equal(BoundsIn(window, ColumnsGridOf(window)), BoundsIn(window, panel));

        var surface = panel.GetVisualDescendants().OfType<Border>().First();
        Assert.Equal(BoundsIn(window, panel), BoundsIn(window, surface));
        Assert.Equal(new Thickness(0), surface.Margin);
        Assert.True(surface.Padding.Left > 0 && surface.Padding.Top > 0, "The viewer's content should not be flush to its edge.");
        var background = Assert.IsAssignableFrom<ISolidColorBrush>(surface.Background);
        Assert.Equal(255, background.Color.A);
        Assert.Equal(1.0, background.Opacity);
    }

    /// <summary>
    /// A row's name is TextPrimaryBrush in both listings, not the theme's own #000 / #FFF.
    /// </summary>
    [AvaloniaFact]
    public async Task RowNames_UseTheTextToken()
    {
        var (window, viewModel) = ShowReady(settings => settings.ShowLocalExplorerPanel = true);
        viewModel.DisplayItems([RemoteItem("report.txt")]);
        await viewModel.LocalExplorer.NavigateAsync(LocalFolder(2));
        Pump(window);

        foreach (var (listing, text) in new[]
        {
            ("ListModeListing", "report.txt"),
            ("LocalListing", "folder-00"),
        })
        {
            var list = Named<ListBox>(window, listing);
            var name = list.GetVisualDescendants().OfType<TextBlock>().First(block => block.Text == text);
            Assert.True(
                window.TryFindResource("TextPrimaryBrush", window.ActualThemeVariant, out var token)
                && token is ISolidColorBrush expected
                && name.Foreground is ISolidColorBrush actual
                && actual.Color == expected.Color,
                $"The name '{text}' in {listing} is not drawn with TextPrimaryBrush.");
        }
    }
}
