using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Views;
using MyPersonalDrive.Views.Explorer;
using MyPersonalDrive.Views.Shell;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The Workspace shell's own promises (docs/archive/PLAN-UX-ROUND-6.md, task I2; pack 02 and 04 §1): the numbers
/// the design tokens fix, the table's header and rows lining up inside the real window, nothing running
/// off the edge at the smallest size, and the inspector's width and its automatic closing (decision D21).
///
/// The narrow-listing behaviour of the table itself (which columns go at which pane width) is C3b's and
/// lives in <see cref="WindowLayoutTests"/>; this file asks what the shell does with it.
/// </summary>
public class WorkspaceLayoutTests : UiTestBase
{
    /// <summary>The window's MinWidth x MinHeight, the smallest the app is designed for.</summary>
    private const double SmallestWidth = 960;
    private const double SmallestHeight = 600;

    // ---- The numbers the tokens fix (02-DESIGN-TOKENS.md: SidebarWidth 236, StatusBarHeight 30) -----------

    /// <summary>
    /// The sidebar is exactly SidebarWidth wide, whatever its labels want, and it is a full-height column
    /// that ends on the status bar rather than running under it.
    /// </summary>
    [AvaloniaFact]
    public void TheSidebar_Is236Wide_AndRunsDownToTheStatusBar()
    {
        var (window, _) = ShowReady();

        var sidebar = Named<Control>(window, "SidebarHost");
        var statusBar = window.GetVisualDescendants().OfType<StatusBar>().Single();
        var sidebarBounds = BoundsIn(window, sidebar);

        Assert.Equal(236, sidebarBounds.Width, precision: 1);
        Assert.Equal(0, sidebarBounds.X, precision: 1);
        Assert.Equal(0, sidebarBounds.Y, precision: 1);
        Assert.Equal(BoundsIn(window, statusBar).Y, sidebarBounds.Bottom, precision: 1);
    }

    /// <summary>
    /// The status bar is exactly StatusBarHeight high, runs the full width of the window (under the
    /// sidebar too) and sits on the bottom edge, with the drawer open or not: the drawer is a row above it,
    /// not a thing that pushes it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStatusBar_Is30High_AndSpansTheWindowsBottomEdge(bool drawerOpen)
    {
        var (window, _) = ShowReady(settings => settings.ShowCommandConsole = drawerOpen);

        var statusBar = window.GetVisualDescendants().OfType<StatusBar>().Single();
        var bounds = BoundsIn(window, statusBar);

        Assert.Equal(30, bounds.Height, precision: 1);
        Assert.Equal(0, bounds.X, precision: 1);
        Assert.Equal(WindowWidth, bounds.Width, precision: 1);
        Assert.Equal(WindowHeight, bounds.Bottom, precision: 1);
    }

    // ---- The table inside the shell -----------------------------------------------------------------------

    /// <summary>
    /// The header and the rows of each pane are one table: the same column widths and the same left edge,
    /// so Name, Modified and Size line up to the pixel. Checked in the real window, where the header sits
    /// in the pane and the rows in the listing under one shared-size scope, at the default layout (split
    /// and inspector open, so the columns are the narrow ones) and at a wide one (one pane, no inspector:
    /// every column). C3b checks each width of the plan on a standalone host; this is the composition.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHeaderAndTheRows_LineUp_InBothPanes(bool splitAndInspector)
    {
        var (window, viewModel) = ShowReady(settings =>
        {
            settings.ShowLocalExplorerPanel = splitAndInspector;
            settings.ShowStatusPanel = splitAndInspector;
        });
        viewModel.DisplayItems([RemoteItem("a-very-long-file-name-that-will-certainly-be-trimmed.txt"), RemoteItem("Development", isFolder: true)]);
        var panes = new List<(string Name, Control Pane, string Listing)> { ("cloud", Named<Control>(window, "CloudPaneView"), "ListModeListing") };
        if (splitAndInspector)
        {
            await viewModel.LocalExplorer.NavigateAsync(LocalFolder(6));
            panes.Add(("local", Named<Control>(window, "LocalPaneView"), "LocalListing"));
        }

        Pump(window);

        foreach (var (name, pane, listingName) in panes)
        {
            Assert.True(pane.IsEffectivelyVisible, $"The {name} pane is not on screen.");
            var header = pane.GetVisualDescendants().OfType<ListingHeader>().Single();
            var listing = Named<ListBox>(window, listingName);
            var rowCells = FirstRowCells(listing);
            var headerCells = HeaderCells(header);

            Assert.Equal(ColumnWidths(rowCells), ColumnWidths(headerCells));
            Assert.Equal(BoundsIn(window, headerCells).X, BoundsIn(window, rowCells).X, precision: 1);
            Assert.Equal(headerCells.Bounds.Width, rowCells.Bounds.Width, precision: 1);

            // The labels sit over the cells they name: "Modified" where the timestamps start, "Size" where
            // the sizes end (when the pane is wide enough to have those columns at all).
            double X(Visual visual, double offset = 0) => BoundsIn(window, visual).X + offset;
            var labels = header.GetVisualDescendants().OfType<TextBlock>().ToList();
            if (ColumnWidths(rowCells)[3] > 0)
            {
                Assert.Equal(X(CellIn(rowCells, 3)), X(labels.Single(t => t.Name == "ModifiedLabel")), precision: 0);
            }

            if (ColumnWidths(rowCells)[4] > 0)
            {
                var size = labels.Single(t => t.Name == "SizeLabel");
                Assert.Equal(X(CellIn(rowCells, 4), CellIn(rowCells, 4).Bounds.Width), X(size, size.Bounds.Width), precision: 0);
            }
        }

        // The wide layout is the one that has every column, so it is also the one that proves the test
        // looked at the full set rather than the narrow plan twice.
        if (!splitAndInspector)
        {
            Assert.All(ColumnWidths(FirstRowCells(Named<ListBox>(window, "ListModeListing"))).Skip(2), width => Assert.True(width > 0));
        }
    }

    /// <summary>
    /// A row is as wide as the slot the listing gives it, in both panes, and that slot is the listing's
    /// width. The defect is the one WindowLayoutTests pins for the local pane (a row that hugs its text, so
    /// Size and Modified land at a different x on every line and the hover covers the name only); here it is
    /// asserted for the cloud pane too and against the listing itself, in the shell's own composition. Enough
    /// rows to scroll, so a viewport that was too narrow would show.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("cloud")]
    [InlineData("local")]
    public async Task ARow_FillsItsListing_InEitherPane(string pane)
    {
        var (window, viewModel) = ShowReady();
        viewModel.DisplayItems(Enumerable.Range(0, 25).Select(i => RemoteItem($"file-{i:00}.txt")).ToArray());
        await viewModel.LocalExplorer.NavigateAsync(LocalFolder(25));
        Pump(window);

        var listing = Named<ListBox>(window, pane == "cloud" ? "ListModeListing" : "LocalListing");
        var item = listing.GetVisualDescendants().OfType<ListBoxItem>().First();
        var row = listing.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("tableRow"));

        Assert.True(listing.Bounds.Width > 0, $"The {pane} listing has no width.");
        Assert.True(
            Math.Abs(row.Bounds.Width - item.Bounds.Width) < 1,
            $"A {pane} row is {row.Bounds.Width:0}px inside a {item.Bounds.Width:0}px item, so it does not fill its slot.");
        // The item is the listing minus, at most, a scroll bar.
        Assert.True(
            item.Bounds.Width >= listing.Bounds.Width - 20 && item.Bounds.Width <= listing.Bounds.Width,
            $"The {pane} item is {item.Bounds.Width:0}px in a {listing.Bounds.Width:0}px listing.");
    }

    // ---- Nothing clipped at the smallest size --------------------------------------------------------------

    /// <summary>
    /// At 960 x 600, the window's own minimum, every region of every page is on screen: inside the window,
    /// with a width and a height, and the controls that sit at the edge of a region (the last button of the
    /// top bar, the status bar's log toggle, the sidebar's footer) inside the region that holds them. A layout
    /// that only fits at 1280 shows up here as a region with no width or one that runs past the window.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("explorer", false)]
    [InlineData("explorer", true)]
    [InlineData("sync", false)]
    [InlineData("sync", true)]
    [InlineData("settings", false)]
    [InlineData("settings", true)]
    public async Task NothingIsClipped_AtTheSmallestWindow(string page, bool drawerOpen)
    {
        var (window, viewModel) = ShowReady(
            settings => settings.ShowCommandConsole = drawerOpen,
            SmallestWidth,
            SmallestHeight);
        switch (page)
        {
            case "sync":
                await viewModel.ShowSyncCommand.ExecuteAsync();
                break;
            case "settings":
                await viewModel.ShowSettingsCommand.ExecuteAsync();
                break;
        }

        Pump(window, SmallestWidth, SmallestHeight);

        var regions = new List<(string Name, Control Region)>
        {
            ("sidebar", Named<Control>(window, "SidebarHost")),
            ("status bar", window.GetVisualDescendants().OfType<StatusBar>().Single()),
        };
        if (drawerOpen)
        {
            regions.Add(("drawer", window.GetVisualDescendants().OfType<BottomDrawer>().Single()));
        }

        switch (page)
        {
            case "explorer":
                var explorer = ExplorerOf(window);
                regions.Add(("explorer", explorer));
                regions.Add(("top bar", Named<Control>(window, "TopBar")));
                regions.Add(("filter bar", explorer.GetVisualDescendants().OfType<KindFilterBar>().Single()));
                regions.Add(("cloud pane", Named<Control>(window, "CloudPaneView")));
                regions.Add(("local pane", Named<Control>(window, "LocalPaneView")));
                break;
            case "sync":
                regions.Add(("sync page", window.GetVisualDescendants().OfType<SyncPanelView>().Single()));
                break;
            case "settings":
                regions.Add(("settings page", window.GetVisualDescendants().OfType<SettingsView>().Single()));
                break;
        }

        foreach (var (name, region) in regions)
        {
            Assert.True(region.IsEffectivelyVisible, $"The {name} is not on screen on the {page} page.");
            var bounds = BoundsIn(window, region);
            Assert.True(bounds.Width > 0 && bounds.Height > 0, $"The {name} is {bounds.Width:0} x {bounds.Height:0} on the {page} page, so it has no room.");
            AssertInside(page, name, bounds, SmallestWidth, SmallestHeight);
        }

        // The edge controls. The sidebar's footer is its last row: if the sidebar's content is taller than
        // the window gives it, this is what falls off the bottom.
        var sidebarBounds = BoundsIn(window, regions[0].Region);
        var compact = ButtonNamed(regions[0].Region, Localizer.Instance.T(StringKeys.Shell.CompactTooltip));
        Assert.True(
            BoundsIn(window, compact).Bottom <= sidebarBounds.Bottom + 0.5,
            $"The sidebar's compact toggle ends at y {BoundsIn(window, compact).Bottom:0} but the sidebar ends at {sidebarBounds.Bottom:0}: its footer is clipped on the {page} page.");

        var statusBar = regions[1].Region;
        var logToggle = ButtonNamed(statusBar, Localizer.Instance.T(StringKeys.StatusBar.CliLog));
        Assert.True(
            BoundsIn(window, logToggle).Right <= SmallestWidth + 0.5,
            "The status bar's CLI log toggle runs off the right edge.");

        if (page == "explorer")
        {
            var topBar = Named<Control>(window, "TopBar");
            var inspectorToggle = topBar.GetVisualDescendants().OfType<ToggleButton>().Last();
            Assert.True(
                BoundsIn(window, inspectorToggle).Right <= BoundsIn(window, topBar).Right + 0.5,
                "The top bar's last button (the inspector toggle) runs past the end of the bar.");
        }
    }

    private static void AssertInside(string page, string name, Rect bounds, double width, double height)
    {
        Assert.True(
            bounds.Left >= -0.5 && bounds.Top >= -0.5 && bounds.Right <= width + 0.5 && bounds.Bottom <= height + 0.5,
            $"The {name} on the {page} page is at ({bounds.Left:0}, {bounds.Top:0})-({bounds.Right:0}, {bounds.Bottom:0}), outside the {width:0} x {height:0} window.");
    }

    // ---- The inspector's width (04 §1 and §5: 260 to 480, persisted) --------------------------------------

    /// <summary>
    /// Dragging the inspector's splitter far to the right squeezes the inspector to 260 and no further, and
    /// dragging it far to the left stops at the widest the window can spare (never over 480); the width
    /// that is left is what is persisted. The split is closed so the only limits in play are the inspector's own.
    /// </summary>
    [AvaloniaFact]
    public void DraggingTheInspectorSplitter_StaysBetween260And480_AndIsPersisted()
    {
        var (window, _) = ShowReady(settings => settings.ShowLocalExplorerPanel = false);
        var explorer = ExplorerOf(window);
        var splitter = Named<Thumb>(window, "InspectorSplitter");
        Assert.True(splitter.IsEffectivelyVisible, "The inspector splitter is not on screen, so there is nothing to drag.");
        Assert.Equal(AppSettings.DefaultInspectorWidth, explorer.InspectorWidth);

        void Drag(double dx)
        {
            var from = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), window)!.Value;
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(dx, 0));
            window.MouseUp(from + new Point(dx, 0), MouseButton.Left);
            Pump(window);
        }

        Drag(-60);
        Assert.Equal(360, explorer.InspectorWidth, precision: 0);
        Assert.Equal(360, LoadSettings().InspectorWidth, precision: 0);

        // Far to the right: the inspector cannot get narrower than 260.
        Drag(900);
        Assert.Equal(AppSettings.MinInspectorWidth, explorer.InspectorWidth);
        Assert.Equal(AppSettings.MinInspectorWidth, Named<Control>(window, "InspectorPane").Bounds.Width, precision: 1);
        Assert.Equal(AppSettings.MinInspectorWidth, LoadSettings().InspectorWidth);

        // Far to the left: it cannot get wider than 480.
        Drag(-2000);
        Assert.Equal(AppSettings.MaxInspectorWidth, explorer.InspectorWidth);
        Assert.Equal(AppSettings.MaxInspectorWidth, Named<Control>(window, "InspectorPane").Bounds.Width, precision: 1);
        Assert.Equal(AppSettings.MaxInspectorWidth, LoadSettings().InspectorWidth);
    }

    /// <summary>
    /// The same limits from the keyboard: Left widens and Right narrows by 16, each press is persisted, and
    /// neither goes past 260 or 480. With the split open the top limit is lower, what the two listings need,
    /// and a splitter held down on that limit must not make the inspector close itself (D21).
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheInspectorSplitterKeys_StepBy16_AndStopAtTheLimits(bool splitOpen)
    {
        var (window, viewModel) = ShowReady(settings => settings.ShowLocalExplorerPanel = splitOpen);
        var explorer = ExplorerOf(window);
        var splitter = Named<Thumb>(window, "InspectorSplitter");
        Assert.True(splitter.IsEffectivelyVisible);
        Assert.True(splitter.Focus(), "The inspector splitter cannot take keyboard focus.");

        Press(window, Key.Left);
        Assert.Equal(316, explorer.InspectorWidth);
        Assert.Equal(316, LoadSettings().InspectorWidth);
        Press(window, Key.Right);
        Press(window, Key.Right);
        Assert.Equal(284, explorer.InspectorWidth);

        for (var i = 0; i < 10; i++)
        {
            Press(window, Key.Right);
        }

        Assert.Equal(AppSettings.MinInspectorWidth, explorer.InspectorWidth);
        Assert.Equal(AppSettings.MinInspectorWidth, LoadSettings().InspectorWidth);

        for (var i = 0; i < 40; i++)
        {
            Press(window, Key.Left);
        }

        Pump(window);
        var widest = ExplorerView.MaxInspectorWidth(ColumnsGridOf(window).Bounds.Width, splitOpen, 0.5);
        Assert.True(widest <= AppSettings.MaxInspectorWidth);
        Assert.Equal(widest, explorer.InspectorWidth, precision: 1);
        Assert.Equal(widest, LoadSettings().InspectorWidth, precision: 1);
        Assert.False(explorer.IsInspectorAutoClosed, "Holding the splitter at its widest closed the inspector: its limit is not the listings' limit.");
        Assert.True(viewModel.IsStatusPanelVisible);
        Assert.True(Named<Control>(window, "CloudPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);
        if (splitOpen)
        {
            Assert.True(Named<Control>(window, "LocalPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);
        }
    }

    /// <summary>
    /// A width read from a hand-edited settings file is clamped on the way in, so the inspector never opens
    /// too narrow to read or wider than 480: the explorer starts at the clamped number and lays out at it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(10, 260)]
    [InlineData(-5, 260)]
    [InlineData(9999, 480)]
    public void APersistedInspectorWidth_IsClamped(double stored, double expected)
    {
        var json = $$"""
            {"CliPath":"/usr/bin/proton-drive","IsAuthenticated":true,"ShowLocalExplorerPanel":false,"InspectorWidth":{{stored}}}
            """;
        var (window, _) = ShowReady(rawSettingsJson: json);

        Assert.Equal(expected, ExplorerOf(window).InspectorWidth);
        Assert.Equal(expected, ColumnsGridOf(window).ColumnDefinitions[4].ActualWidth, precision: 1);
        Assert.Equal(expected, Named<Control>(window, "InspectorPane").Bounds.Width, precision: 1);
    }

    // ---- D21 in a real window -----------------------------------------------------------------------------

    /// <summary>
    /// D21 at the default window: 1280 wide with the split and the inspector open there is room for both,
    /// so the inspector shows at its stored width and each listing keeps at least its minimum.
    /// </summary>
    [AvaloniaFact]
    public void At1280WithTheSplit_TheInspectorShows()
    {
        var (window, viewModel) = ShowReady();
        var explorer = ExplorerOf(window);
        var columns = ColumnsGridOf(window);

        Assert.True(viewModel.IsLocalExplorerPanelVisible);
        Assert.True(viewModel.IsStatusPanelVisible);
        Assert.False(explorer.IsInspectorAutoClosed);
        Assert.True(Named<Control>(window, "InspectorPane").IsEffectivelyVisible, "The inspector is not showing at 1280.");
        Assert.Equal(explorer.InspectorWidth, columns.ColumnDefinitions[4].ActualWidth, precision: 1);
        Assert.True(Named<Control>(window, "CloudPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);
        Assert.True(Named<Control>(window, "LocalPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);
    }

    /// <summary>
    /// D21 where it bites: at the smallest window, with the split open, showing the inspector would leave
    /// each listing about 205 px, under <see cref="ExplorerView.MinimumListingWidth"/> (278). So the inspector
    /// closes by itself, its column collapses to 0 and its splitter goes, and the user's choice is left alone:
    /// the top bar's toggle still reads "on", the view model still says visible and the settings file still
    /// says ShowStatusPanel.
    /// </summary>
    [AvaloniaFact]
    public void WhenAListingWouldGetTooNarrow_TheInspectorClosesByItself_AndTheChoiceIsKept()
    {
        var (window, viewModel) = ShowReady(width: SmallestWidth, height: SmallestHeight);
        var explorer = ExplorerOf(window);
        var columns = ColumnsGridOf(window);

        // The premise: with the inspector open, a pane would be under the minimum.
        var paneWithInspector = (columns.Bounds.Width - 2 * ExplorerView.SplitterWidth - explorer.InspectorWidth) / 2;
        Assert.True(paneWithInspector < ExplorerView.MinimumListingWidth, $"A pane would be {paneWithInspector:0} px, so this width does not exercise D21.");

        Assert.True(explorer.IsInspectorAutoClosed, "The inspector stayed open although its listings would be under the minimum.");
        Assert.False(Named<Control>(window, "InspectorPane").IsEffectivelyVisible);
        Assert.False(Named<Control>(window, "InspectorSplitter").IsEffectivelyVisible);
        Assert.Equal(0, columns.ColumnDefinitions[4].ActualWidth);
        Assert.True(Named<Control>(window, "CloudPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);
        Assert.True(Named<Control>(window, "LocalPaneView").Bounds.Width >= ExplorerView.MinimumListingWidth);

        // Layout only: nothing about the preference changed.
        Assert.True(viewModel.IsStatusPanelVisible, "The auto-close wrote the user's preference into the view model.");
        Assert.True(LoadSettings().ShowStatusPanel, "The auto-close wrote ShowStatusPanel to the settings file.");
        var inspectorToggle = Named<Control>(window, "TopBar").GetVisualDescendants().OfType<ToggleButton>().Last();
        Assert.True(inspectorToggle.IsChecked, "The top bar's inspector toggle reads off while the user's choice is on.");
    }

    /// <summary>
    /// And it comes back: the decision is a function of the width and of the split, not a latch. Widening the
    /// window is one way (laid out by hand, as in the narrow-listing tests: a shown headless window cannot be
    /// resized); closing the split, which leaves the one remaining listing the room, is the other, and opening
    /// it again closes the inspector again.
    /// </summary>
    [AvaloniaFact]
    public async Task TheInspectorComesBack_WhenThereIsRoomAgain()
    {
        var (window, viewModel) = ShowReady(width: SmallestWidth, height: SmallestHeight);
        var explorer = ExplorerOf(window);
        var inspector = Named<Control>(window, "InspectorPane");
        Assert.True(explorer.IsInspectorAutoClosed);

        // Closing the split: one listing needs far less than two.
        await viewModel.ToggleLocalExplorerPanelCommand.ExecuteAsync();
        Pump(window, SmallestWidth, SmallestHeight);
        Assert.False(explorer.IsInspectorAutoClosed, "Closing the split did not bring the inspector back.");
        Assert.True(inspector.IsEffectivelyVisible);
        Assert.Equal(explorer.InspectorWidth, ColumnsGridOf(window).ColumnDefinitions[4].ActualWidth, precision: 1);

        await viewModel.ToggleLocalExplorerPanelCommand.ExecuteAsync();
        Pump(window, SmallestWidth, SmallestHeight);
        Assert.True(explorer.IsInspectorAutoClosed, "Opening the split again did not close the inspector again.");
        Assert.False(inspector.IsEffectivelyVisible);

        // Widening the window.
        Pump(window, WindowWidth, WindowHeight);
        Assert.False(explorer.IsInspectorAutoClosed, "Widening the window to 1280 did not bring the inspector back.");
        Assert.True(inspector.IsEffectivelyVisible);
        Assert.Equal(explorer.InspectorWidth, ColumnsGridOf(window).ColumnDefinitions[4].ActualWidth, precision: 1);
        Assert.True(viewModel.IsStatusPanelVisible);
    }
}
