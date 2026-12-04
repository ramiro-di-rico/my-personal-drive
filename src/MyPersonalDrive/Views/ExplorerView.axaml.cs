using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MyPersonalDrive.Services;
using MyPersonalDrive.ViewModels;

namespace MyPersonalDrive.Views;

/// <summary>
/// The explorer page: the top bar, the filters, the cloud and local panes side by side, the inspector
/// and the preview panel. Markup, plus what concerns the layout between the panes — the
/// splitter's reset gesture, the local pane's column, the inspector's width and its automatic closing
/// on a narrow window — and which pane has focus.
/// </summary>
public partial class ExplorerView : UserControl
{
    /// <summary>
    /// D21 (docs/archive/PLAN-UX-ROUND-6.md, pack 01): when showing the inspector would leave a listing pane
    /// narrower than this, the inspector column closes for layout only and comes back when there is room.
    /// It is what the table needs to keep Kind, a 160 px Name and Sync once it has hidden Modified, Actions
    /// and Size (<see cref="Explorer.ListingColumnPlan"/>, 278 px). It is a layout rule: it never writes
    /// <c>ShowStatusPanel</c>.
    /// </summary>
    internal static readonly double MinimumListingWidth = Explorer.ListingColumnPlan.RequiredWidth(
        hasActions: true,
        Explorer.HiddenColumns.Modified | Explorer.HiddenColumns.Actions | Explorer.HiddenColumns.Size);

    /// <summary>The width of each splitter's hit area (the 7 in ExplorerView.axaml).</summary>
    internal const double SplitterWidth = 7;

    private const double InspectorKeyboardStep = 16;

    private AppSettingsService? _settingsService;
    private double _inspectorWidth = AppSettings.DefaultInspectorWidth;

    public ExplorerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        ExplorerColumnsGrid.SizeChanged += (_, _) => ApplyInspectorLayout();
    }

    /// <summary>
    /// True while the user wants the inspector (<c>IsStatusPanelVisible</c>) but the window is too narrow
    /// to show it (D21). Layout state only: nothing is persisted.
    /// </summary>
    public bool IsInspectorAutoClosed { get; private set; }

    /// <summary>The inspector's width in pixels while it is shown (persisted as <c>InspectorWidth</c>).</summary>
    public double InspectorWidth => _inspectorWidth;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        // ExplorerColumnsGrid.ColumnDefinitions[2] is star-sized so the splitter can resize it —
        // which also means it doesn't shrink to 0 on its own just because IsVisible on its content
        // goes false, the way an Auto column (the Status sidebar's) does. Kept in sync here instead.
        viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ApplyLocalExplorerPanelColumnWidth(viewModel.IsLocalExplorerPanelVisible);

        _inspectorWidth = (_settingsService ??= new AppSettingsService()).Load().InspectorWidth;
        ApplyInspectorLayout();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not MainWindowViewModel viewModel)
        {
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsLocalExplorerPanelVisible))
        {
            ApplyLocalExplorerPanelColumnWidth(viewModel.IsLocalExplorerPanelVisible);
            ApplyInspectorLayout();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsStatusPanelVisible))
        {
            ApplyInspectorLayout();
        }
    }

    /// <summary>
    /// Puts the keyboard cursor in the search box (Ctrl+F): the active pane's quick filter, which is the
    /// local pane's own when focus is there, otherwise the top bar's <c>CloudSearchBox</c>.
    /// </summary>
    public void FocusSearch()
    {
        if (ActivePaneIsLocal())
        {
            LocalPaneView.FocusSearch();
        }
        else
        {
            TopBar.FindControl<TextBox>("CloudSearchBox")?.Focus();
        }
    }

    /// <summary>Gives the cloud list focus so arrow keys and Enter work without a click first.</summary>
    public void FocusList() => CloudPaneView.FocusList();

    /// <summary>
    /// "This computer" in the sidebar: the split is already open, so put the keyboard cursor in the local
    /// listing (decision D1). Posted, because the pane was only just made visible and cannot take focus
    /// before it has been laid out.
    /// </summary>
    public void FocusLocalPane()
        => Dispatcher.UIThread.Post(
            () =>
            {
                // An empty or still-loading folder has no row to land on: the pane's own filter is the next best.
                if (!FocusListing(LocalPaneView.FindControl<ListBox>("LocalListing")))
                {
                    LocalPaneView.FocusSearch();
                }
            },
            DispatcherPriority.Background);

    /// <summary>
    /// Puts focus on a listing: the selected row, else the first. A ListBox is not itself focusable in
    /// Avalonia 12 (Tab lands on its ListBoxItems), so <c>list.Focus()</c> alone does nothing.
    /// </summary>
    internal static bool FocusListing(ListBox? list)
    {
        if (list is null)
        {
            return false;
        }

        if (list.Focus())
        {
            return true;
        }

        return list.ContainerFromIndex(Math.Max(list.SelectedIndex, 0)) is Control row && row.Focus();
    }

    /// <summary>
    /// Which pane a keystroke belongs to. Focus decides it, and the cloud pane is the default —
    /// the local pane can be hidden entirely, so "wherever focus last was" has to fall back to the
    /// pane that is always there.
    /// </summary>
    public bool ActivePaneIsLocal()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused)
        {
            return false;
        }

        for (var visual = focused; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is LocalPane)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Avalonia's <see cref="GridSplitter"/> drags star-sized columns for free but has no built-in
    /// reset gesture; double-click puts the cloud/local split back to 50/50
    /// (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md Task 3). Code-behind because it manipulates the visual
    /// tree's own `Grid.ColumnDefinitions`, not view-model state.
    /// </summary>
    private void ExplorerSplitter_DoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (sender is not Control { Parent: Grid grid })
        {
            return;
        }

        grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        ApplyInspectorLayout();
    }

    private void ExplorerSplitter_DragCompleted(object? sender, VectorEventArgs e) => ApplyInspectorLayout();

    private readonly ExplorerSplitState _explorerSplit = new();

    /// <summary>
    /// Collapses/restores the local pane's star-sized column directly, since toggling `IsVisible`
    /// on its content (done via binding in XAML) has no effect on a `*` column's own width — unlike
    /// an `Auto` column, which already shrinks to 0 the moment its content stops participating in
    /// layout. Which widths to save and restore is <see cref="ExplorerSplitState"/>'s decision, so
    /// it can be tested without a rendered window.
    /// </summary>
    private void ApplyLocalExplorerPanelColumnWidth(bool visible)
    {
        var remote = ExplorerColumnsGrid.ColumnDefinitions[0];
        var local = ExplorerColumnsGrid.ColumnDefinitions[2];

        var (newRemote, newLocal) = visible
            ? _explorerSplit.Restore()
            : _explorerSplit.Collapse(remote.Width, local.Width);

        remote.Width = newRemote;
        local.Width = newLocal;
    }

    // ---- The inspector column (pack 04 §1 and §5, decision D21) -------------------------------------

    /// <summary>
    /// Shows or hides the inspector and its splitter, and sizes column 4. The user's wish is
    /// <c>IsStatusPanelVisible</c>; D21 can overrule it for the current layout without touching it.
    /// </summary>
    private void ApplyInspectorLayout()
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var wanted = viewModel.IsStatusPanelVisible;
        var fits = !wanted || InspectorFits(ExplorerColumnsGrid.Bounds.Width, _inspectorWidth, viewModel.IsLocalExplorerPanelVisible, CloudShare());

        IsInspectorAutoClosed = wanted && !fits;

        var show = wanted && fits;
        InspectorPane.IsVisible = show;
        InspectorSplitter.IsVisible = show;
        ExplorerColumnsGrid.ColumnDefinitions[4].Width = new GridLength(show ? _inspectorWidth : 0);
    }

    /// <summary>
    /// The cloud pane's share of the two panes' width (0..1), from their star columns. An even share when
    /// either column has been given an absolute width, which a drag of the splitter does not do.
    /// </summary>
    private double CloudShare()
    {
        var cloud = ExplorerColumnsGrid.ColumnDefinitions[0].Width;
        var local = ExplorerColumnsGrid.ColumnDefinitions[2].Width;
        return cloud.IsStar && local.IsStar && cloud.Value + local.Value > 0
            ? cloud.Value / (cloud.Value + local.Value)
            : 0.5;
    }

    /// <summary>
    /// Whether the inspector can take <paramref name="inspectorWidth"/> and leave every visible listing pane
    /// at least <see cref="MinimumListingWidth"/>. Independent of whether the inspector is showing now, so
    /// closing it cannot make it reopen and flicker. A grid that has not been laid out yet (width 0) fits:
    /// there is nothing to judge until it has a size.
    /// </summary>
    internal static bool InspectorFits(double gridWidth, double inspectorWidth, bool splitOpen, double cloudShare)
        => gridWidth <= 0 || gridWidth - SplitterWidth - inspectorWidth >= ListingAreaNeeded(splitOpen, cloudShare);

    /// <summary>
    /// The widest the inspector may be dragged before it would trip <see cref="InspectorFits"/>: the
    /// persisted range, narrowed by what the listing panes need.
    /// </summary>
    internal static double MaxInspectorWidth(double gridWidth, bool splitOpen, double cloudShare)
    {
        var room = gridWidth <= 0 ? AppSettings.MaxInspectorWidth : gridWidth - SplitterWidth - ListingAreaNeeded(splitOpen, cloudShare);
        return Math.Clamp(room, AppSettings.MinInspectorWidth, AppSettings.MaxInspectorWidth);
    }

    /// <summary>The width the listing panes together need: one pane, or two plus the splitter, the narrower at its share.</summary>
    private static double ListingAreaNeeded(bool splitOpen, double cloudShare)
    {
        if (!splitOpen)
        {
            return MinimumListingWidth;
        }

        var narrowerShare = Math.Clamp(Math.Min(cloudShare, 1 - cloudShare), 0.05, 0.5);
        return (MinimumListingWidth / narrowerShare) + SplitterWidth;
    }

    private void InspectorSplitter_DragDelta(object? sender, VectorEventArgs e)
    {
        // The splitter is the inspector's left edge: dragging left widens it.
        SetInspectorWidth(_inspectorWidth - e.Vector.X);
        e.Handled = true;
    }

    private void InspectorSplitter_DragCompleted(object? sender, VectorEventArgs e) => PersistInspectorWidth();

    /// <summary>Left and Right resize it from the keyboard, as a focused GridSplitter would.</summary>
    private void InspectorSplitter_KeyDown(object? sender, KeyEventArgs e)
    {
        var step = e.Key switch
        {
            Key.Left => InspectorKeyboardStep,
            Key.Right => -InspectorKeyboardStep,
            _ => 0,
        };

        if (step == 0)
        {
            return;
        }

        SetInspectorWidth(_inspectorWidth + step);
        PersistInspectorWidth();
        e.Handled = true;
    }

    private void SetInspectorWidth(double width)
    {
        var splitOpen = DataContext is MainWindowViewModel { IsLocalExplorerPanelVisible: true };
        var max = MaxInspectorWidth(ExplorerColumnsGrid.Bounds.Width, splitOpen, CloudShare());
        _inspectorWidth = Math.Clamp(width, AppSettings.MinInspectorWidth, max);
        ExplorerColumnsGrid.ColumnDefinitions[4].Width = new GridLength(_inspectorWidth);
    }

    /// <summary>Once per drag, not per pointer move: a write is a read-modify-write of settings.json.</summary>
    private void PersistInspectorWidth()
    {
        var width = _inspectorWidth;
        (_settingsService ??= new AppSettingsService()).Update(settings => settings.InspectorWidth = width);
    }
}
