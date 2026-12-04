using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.Views;
using MyPersonalDrive.Views.Explorer;
using MyPersonalDrive.Views.Shell;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The chains the Workspace shell adds between its parts (docs/archive/PLAN-UX-ROUND-6.md, task I2): the sidebar
/// reaching into the explorer and the drawer (decisions D1 and D14), the shortcuts that reach the same
/// places, the order Tab walks the regions in (pack 04 §6) and the single search box Ctrl+F belongs to.
/// Each needs two or three views of the shell to work together, which is why a view-model test cannot
/// see them.
/// </summary>
public class WorkspaceNavigationTests : UiTestBase
{
    // ---- D14: the drawer ----------------------------------------------------------------------------------

    /// <summary>
    /// A fresh install starts with the drawer shut (decision D14): the window has no drawer, and the status
    /// bar's log toggle is how it opens. A settings file with no ShowCommandConsole in it is the fresh install.
    /// </summary>
    [AvaloniaFact]
    public void TheDrawer_IsClosedByDefault_OnAFreshSettingsFile()
    {
        var (window, viewModel) = ShowReady(rawSettingsJson: "{}");

        Assert.False(viewModel.Console.IsCommandConsoleVisible);
        var drawer = window.GetVisualDescendants().OfType<BottomDrawer>().Single();
        Assert.False(drawer.IsEffectivelyVisible, "The drawer is on screen on a fresh install.");
        Assert.Equal(0, drawer.Bounds.Height);
    }

    /// <summary>
    /// "Transfers" in the sidebar opens the drawer on its Transfers tab, and, with the drawer already open on
    /// the CLI log, switches it to Transfers instead of closing it. Through a real click on the sidebar's
    /// button, since the chain is button, sidebar view model, the shell's console, the drawer.
    /// </summary>
    [AvaloniaFact]
    public void TheSidebarsTransfers_OpensTheDrawerOnTheTransfersTab()
    {
        var (window, viewModel) = ShowReady();
        var sidebar = Named<Control>(window, "SidebarHost");
        var drawer = window.GetVisualDescendants().OfType<BottomDrawer>().Single();
        Assert.False(drawer.IsEffectivelyVisible);

        Click(window, ButtonNamed(sidebar, Localizer.Instance.T(StringKeys.Shell.Transfers)));
        Pump(window);

        Assert.True(drawer.IsEffectivelyVisible, "Transfers in the sidebar did not open the drawer.");
        Assert.Equal(DrawerTab.Transfers, viewModel.Console.ActiveDrawerTab);
        Assert.True(drawer.GetVisualDescendants().OfType<TransferQueuePanel>().Single().IsEffectivelyVisible, "The Transfers tab's body is not showing.");
        Assert.True(BoundsIn(window, drawer).Height > 36, "The drawer has no body under its header.");

        // On the log tab, Transfers moves to the queue and leaves the drawer open.
        viewModel.Console.ShowLogCommand.Execute(null);
        Pump(window);
        Assert.Equal(DrawerTab.Log, viewModel.Console.ActiveDrawerTab);
        Assert.False(drawer.GetVisualDescendants().OfType<TransferQueuePanel>().Single().IsEffectivelyVisible);

        Click(window, ButtonNamed(sidebar, Localizer.Instance.T(StringKeys.Shell.Transfers)));
        Pump(window);
        Assert.True(drawer.IsEffectivelyVisible, "Transfers closed a drawer that was already open.");
        Assert.Equal(DrawerTab.Transfers, viewModel.Console.ActiveDrawerTab);
    }

    /// <summary>The status bar's CLI log button opens the drawer and, pressed again, closes it.</summary>
    [AvaloniaFact]
    public void TheStatusBarsLogToggle_OpensAndClosesTheDrawer()
    {
        var (window, viewModel) = ShowReady();
        var statusBar = window.GetVisualDescendants().OfType<StatusBar>().Single();
        var drawer = window.GetVisualDescendants().OfType<BottomDrawer>().Single();
        var toggle = ButtonNamed(statusBar, Localizer.Instance.T(StringKeys.StatusBar.CliLog));

        Click(window, toggle);
        Pump(window);
        Assert.True(viewModel.Console.IsCommandConsoleVisible);
        Assert.True(drawer.IsEffectivelyVisible, "The status bar's log toggle did not show the drawer.");
        // The bar stays where it was: the drawer opens above it.
        Assert.Equal(WindowHeight, BoundsIn(window, statusBar).Bottom, precision: 1);
        Assert.Equal(BoundsIn(window, statusBar).Y, BoundsIn(window, drawer).Bottom, precision: 1);

        Click(window, toggle);
        Pump(window);
        Assert.False(viewModel.Console.IsCommandConsoleVisible);
        Assert.False(drawer.IsEffectivelyVisible, "The status bar's log toggle did not hide the drawer again.");
    }

    /// <summary>Ctrl+` is the same command as the status bar's toggle, from the keyboard, wherever focus is.</summary>
    [AvaloniaFact]
    public void CtrlBacktick_TogglesTheDrawer()
    {
        var (window, viewModel) = ShowReady();
        var drawer = window.GetVisualDescendants().OfType<BottomDrawer>().Single();

        Press(window, Key.OemTilde, RawInputModifiers.Control);
        Pump(window);
        Assert.True(viewModel.Console.IsCommandConsoleVisible, "Ctrl+` did not open the drawer.");
        Assert.True(drawer.IsEffectivelyVisible);

        Press(window, Key.OemTilde, RawInputModifiers.Control);
        Pump(window);
        Assert.False(viewModel.Console.IsCommandConsoleVisible, "Ctrl+` did not close the drawer.");
        Assert.False(drawer.IsEffectivelyVisible);
    }

    // ---- D1: "This computer" -------------------------------------------------------------------------------

    /// <summary>
    /// "This computer" in the sidebar, with the split closed, opens the split and puts the keyboard cursor in
    /// the local pane (decision D1). The chain is the sidebar's button, a command that opens the split, an
    /// event the window forwards to the explorer, and a focus request that has to wait until the pane has been
    /// laid out: the pane was hidden a moment before. Pumped properly, so the dispatcher's Background post
    /// runs after the layout it depends on, as it does in the running app.
    /// </summary>
    [AvaloniaFact]
    public async Task ThisComputer_OpensTheSplit_AndPutsFocusInTheLocalPane()
    {
        var (window, viewModel) = ShowReady(settings => settings.ShowLocalExplorerPanel = false);
        await viewModel.LocalExplorer.NavigateAsync(LocalFolder(5));
        Pump(window);
        var localPane = Named<LocalPane>(window, "LocalPaneView");
        Assert.False(viewModel.IsLocalExplorerPanelVisible);
        Assert.False(localPane.IsEffectivelyVisible);

        var thisComputer = ButtonNamed(Named<Control>(window, "SidebarHost"), viewModel.Sidebar.Locations[^1].AccessibleName);
        Click(window, thisComputer);
        Pump(window);

        Assert.True(viewModel.IsLocalExplorerPanelVisible, "\"This computer\" did not open the split.");
        Assert.True(localPane.IsEffectivelyVisible);
        Assert.True(BoundsIn(window, localPane).Width > 0, "The local pane is open but has no width.");
        var focused = FocusedElement(window);
        Assert.True(
            focused is not null && (focused == localPane || focused.GetVisualAncestors().Contains(localPane)),
            $"Focus is on {focused?.GetType().Name ?? "nothing"}, not inside the local pane.");
    }

    /// <summary>
    /// The same from the other pages: leaving Settings for "This computer" goes back to the explorer, opens
    /// the split and focuses the local pane in one gesture.
    /// </summary>
    [AvaloniaFact]
    public async Task ThisComputer_FromSettings_ReturnsToTheExplorer_AndFocusesTheLocalPane()
    {
        var (window, viewModel) = ShowReady();
        await viewModel.LocalExplorer.NavigateAsync(LocalFolder(5));
        await viewModel.ShowSettingsCommand.ExecuteAsync();
        Pump(window);
        var localPane = Named<LocalPane>(window, "LocalPaneView");
        Assert.False(localPane.IsEffectivelyVisible, "The local pane is on screen behind the settings page.");

        Click(window, ButtonNamed(Named<Control>(window, "SidebarHost"), viewModel.Sidebar.Locations[^1].AccessibleName));
        Pump(window);

        Assert.True(viewModel.IsExplorerView);
        Assert.True(localPane.IsEffectivelyVisible);
        var focused = FocusedElement(window);
        Assert.True(
            focused is not null && focused.GetVisualAncestors().Contains(localPane),
            $"Focus is on {focused?.GetType().Name ?? "nothing"}, not inside the local pane.");
    }

    // ---- Tab order (04 §6) --------------------------------------------------------------------------------

    /// <summary>
    /// Walking Tab from the first control of the sidebar visits the regions in the order pack 04 §6 sets:
    /// sidebar, top bar, filter chips, the cloud table, the local pane (when open), the inspector, the
    /// drawer (when open) and the status bar. The region of every stop is recorded and the order of first
    /// visits is compared; it does not pin each stop, which would break the first time a button is added.
    /// The splitters between the panes are stops too, and belong to no region of the list.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tab_WalksTheRegionsInOrder(bool drawerOpen)
    {
        var (window, viewModel) = ShowReady(settings => settings.ShowCommandConsole = drawerOpen);

        // The filter chips come from what the folder holds, so an empty folder has none and the walk would
        // have no filter bar to visit.
        viewModel.DisplayItems([RemoteItem("Development", isFolder: true), RemoteItem("notes.txt"), RemoteItem("photo.jpg")]);
        Pump(window);
        Assert.NotEmpty(viewModel.KindFilters);
        Assert.True(Named<Control>(window, "LocalPaneView").IsEffectivelyVisible, "The local pane has to be open for this walk.");
        Assert.True(Named<Control>(window, "InspectorPane").IsEffectivelyVisible, "The inspector has to be open for this walk.");

        var sidebar = Named<Control>(window, "SidebarHost");
        var first = sidebar.GetVisualDescendants().OfType<InputElement>().First(IsTabStop);
        Assert.True(first.Focus(), "The first control of the sidebar cannot take focus.");

        var visited = new List<string>();
        void Note()
        {
            if (RegionOf(FocusedElement(window)) is { } region && (visited.Count == 0 || visited[^1] != region))
            {
                visited.Add(region);
            }
        }

        // The walk ends on the status bar's last control: one more Tab wraps round to the start.
        var lastStop = window.GetVisualDescendants().OfType<StatusBar>().Single().GetVisualDescendants().OfType<InputElement>().Last(IsTabStop);

        Note();
        for (var i = 0; i < 150; i++)
        {
            Press(window, Key.Tab);
            Note();
            if (FocusedElement(window) == lastStop)
            {
                break;
            }
        }

        // First visits, in order. A region reached again later (focus wrapping round) does not count twice.
        var order = visited.Distinct().ToList();
        var expected = new List<string> { "sidebar", "top bar", "filter bar", "cloud pane", "local pane", "inspector" };
        if (drawerOpen)
        {
            expected.Add("drawer");
        }

        expected.Add("status bar");

        Assert.Equal(expected, order);
    }

    private static bool IsTabStop(InputElement element)
        => element.Focusable && element.IsTabStop && element.IsEffectivelyVisible && element.IsEffectivelyEnabled;

    /// <summary>Which region of pack 04 §6 holds the element; <c>null</c> for the ones the list does not name (splitters, the alert strip).</summary>
    private static string? RegionOf(Visual? element)
    {
        for (var visual = element; visual is not null; visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case Sidebar:
                    return "sidebar";
                case ExplorerTopBar:
                    return "top bar";
                case KindFilterBar:
                    return "filter bar";
                case CloudPane:
                    return "cloud pane";
                case LocalPane:
                    return "local pane";
                case Inspector:
                    return "inspector";
                case BottomDrawer:
                    return "drawer";
                case StatusBar:
                    return "status bar";
            }
        }

        return null;
    }

    // ---- The search box ------------------------------------------------------------------------------------

    /// <summary>
    /// There is one control named CloudSearchBox in the whole window (the old cloud pane's box is gone, the
    /// top bar owns the only one), Ctrl+F puts focus in it from anywhere that is not the local pane, and
    /// there is no second box for the shortcut to land on instead.
    /// </summary>
    [AvaloniaFact]
    public void ThereIsOneCloudSearchBox_AndCtrlFFocusesIt()
    {
        var (window, _) = ShowReady();

        var boxes = window.GetVisualDescendants().OfType<Control>().Where(control => control.Name == "CloudSearchBox").ToList();
        var box = Assert.Single(boxes);
        Assert.IsType<TextBox>(box);
        Assert.True(box.GetVisualAncestors().OfType<ExplorerTopBar>().Any(), "The one CloudSearchBox is not in the top bar.");
        Assert.True(box.IsEffectivelyVisible);

        // From the sidebar, where the explorer's own focus helpers are not in play.
        var sidebarButton = Named<Control>(window, "SidebarHost").GetVisualDescendants().OfType<Button>().First(IsTabStop);
        sidebarButton.Focus();
        Assert.NotSame(box, FocusedElement(window));

        Press(window, Key.F, RawInputModifiers.Control);

        Assert.Same(box, FocusedElement(window));
    }
}
