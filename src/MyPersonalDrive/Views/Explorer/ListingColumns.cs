using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace MyPersonalDrive.Views.Explorer;

/// <summary>
/// Hides the table's less important columns when a listing is narrow (decision D21), the same ones
/// at the same moment in the column header and in every row, so their cells stay on the same x.
/// What fits is <see cref="ListingColumnPlan"/>; this is the attached behaviour that feeds it and
/// applies the answer. It is attached properties because the rows are DataTemplates in resource
/// dictionaries with no code-behind, and because <c>ColumnDefinition</c> is not a styleable element,
/// so a style cannot set a column's width.
///
/// Three pieces, all declared in markup:
/// <list type="number">
///   <item><c>explorer:ListingColumns.Track="True"</c> on the listing's <c>ListBox</c>. It watches the
///   width the rows are laid out in (the ScrollViewer's viewport, which excludes a scrollbar that takes
///   layout space) and stores the columns to hide in <see cref="HiddenProperty"/> on the nearest
///   ancestor with <c>Grid.IsSharedSizeScope</c> (the pane's table area, which is what the header
///   and the listing already share), or on the listing itself when there is none. Set
///   <c>HasActions="False"</c> on a listing whose rows have no Actions column (the local pane).</item>
///   <item><see cref="HiddenProperty"/> is inherited, so the header and every realized row, which are
///   all below that ancestor, see it without any wiring.</item>
///   <item><c>explorer:ListingColumns.Follow="True"</c> on the cell Grid of the header and of each
///   row. When <see cref="HiddenProperty"/> changes, or the Grid is attached, it sets the width of the
///   Modified, Size and Actions columns (found by their SharedSizeGroup) to 0 or back to their
///   slot, and hides the cells in them. A cell that is hidden with IsVisible is not measured, not hit
///   tested and not announced.</item>
/// </list>
/// The decision belongs to the listing, not to the window: in the split, each pane decides from its
/// own width. The header and the listing must be under one <c>Grid.IsSharedSizeScope</c> (the column
/// contract in ListingHeader.axaml already requires it), or the header does not see the answer.
/// </summary>
internal sealed class ListingColumns : AvaloniaObject
{
    private const string ModifiedGroup = "ListingColModified";
    private const string SizeGroup = "ListingColSize";
    private const string ActionsGroup = "ListingColActions";

    /// <summary>The columns currently hidden. Inherited, so a row or header cell Grid reads the value set on the shared ancestor.</summary>
    public static readonly AttachedProperty<HiddenColumns> HiddenProperty =
        AvaloniaProperty.RegisterAttached<ListingColumns, Control, HiddenColumns>("Hidden", HiddenColumns.None, inherits: true);

    /// <summary>On the listing's ListBox: decide the hidden columns from its width.</summary>
    public static readonly AttachedProperty<bool> TrackProperty =
        AvaloniaProperty.RegisterAttached<ListingColumns, Control, bool>("Track");

    /// <summary>On a listing whose rows have an Actions column (the default); false for the local pane.</summary>
    public static readonly AttachedProperty<bool> HasActionsProperty =
        AvaloniaProperty.RegisterAttached<ListingColumns, Control, bool>("HasActions", defaultValue: true);

    /// <summary>On the cell Grid of the header and of each row: follow <see cref="HiddenProperty"/>.</summary>
    public static readonly AttachedProperty<bool> FollowProperty =
        AvaloniaProperty.RegisterAttached<ListingColumns, Control, bool>("Follow");

    static ListingColumns()
    {
        TrackProperty.Changed.AddClassHandler<Control>(OnTrackChanged);
        HasActionsProperty.Changed.AddClassHandler<Control>((listing, _) => Decide(listing));
        FollowProperty.Changed.AddClassHandler<Grid>(OnFollowChanged);
        HiddenProperty.Changed.AddClassHandler<Grid>((grid, _) => Apply(grid));
    }

    public static HiddenColumns GetHidden(Control control) => control.GetValue(HiddenProperty);

    public static void SetHidden(Control control, HiddenColumns value) => control.SetValue(HiddenProperty, value);

    public static bool GetTrack(Control control) => control.GetValue(TrackProperty);

    public static void SetTrack(Control control, bool value) => control.SetValue(TrackProperty, value);

    public static bool GetHasActions(Control control) => control.GetValue(HasActionsProperty);

    public static void SetHasActions(Control control, bool value) => control.SetValue(HasActionsProperty, value);

    public static bool GetFollow(Control control) => control.GetValue(FollowProperty);

    public static void SetFollow(Control control, bool value) => control.SetValue(FollowProperty, value);

    // ---- the listing: width in, columns to hide out ----

    private static void OnTrackChanged(Control listing, AvaloniaPropertyChangedEventArgs e)
    {
        // Idempotent, like RowTap: removing a handler that is not attached is a no-op.
        listing.SizeChanged -= OnListingSizeChanged;
        listing.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnListingScrollChanged);
        listing.AttachedToVisualTree -= OnListingAttached;
        if (e.NewValue is true)
        {
            listing.SizeChanged += OnListingSizeChanged;
            // The viewport is what shrinks when a scrollbar that takes layout space appears, which
            // moves no edge of the ListBox itself.
            listing.AddHandler(ScrollViewer.ScrollChangedEvent, OnListingScrollChanged);
            listing.AttachedToVisualTree += OnListingAttached;
            Decide(listing);
        }
    }

    private static void OnListingAttached(object? sender, VisualTreeAttachmentEventArgs e) => Decide((Control)sender!);

    private static void OnListingSizeChanged(object? sender, SizeChangedEventArgs e) => Decide((Control)sender!);

    private static void OnListingScrollChanged(object? sender, ScrollChangedEventArgs e) => Decide((Control)sender!);

    private static void Decide(Control listing)
    {
        if (!GetTrack(listing) || !listing.IsAttachedToVisualTree())
        {
            return;
        }

        // The width the rows get: the ScrollViewer's viewport, so a classic scrollbar is already
        // taken off. Before the template has a viewport (or in a listing with none) the control's own width.
        var width = (listing as ListBox)?.Scroll is ScrollViewer { Viewport.Width: > 0 } scroll
            ? scroll.Viewport.Width
            : listing.Bounds.Width;

        var hidden = ListingColumnPlan.Decide(width, GetHasActions(listing));
        var holder = SharedSizeScopeOf(listing);
        if (GetHidden(holder) != hidden)
        {
            SetHidden(holder, hidden);
        }
    }

    /// <summary>The nearest ancestor that is a shared-size scope, which the header and the listing share, else the listing.</summary>
    private static Control SharedSizeScopeOf(Control listing)
    {
        for (var visual = listing.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Control control && Grid.GetIsSharedSizeScope(control))
            {
                return control;
            }
        }

        return listing;
    }

    // ---- a header or row's cell Grid: columns out ----

    private static void OnFollowChanged(Grid grid, AvaloniaPropertyChangedEventArgs e)
    {
        grid.AttachedToVisualTree -= OnGridAttached;
        if (e.NewValue is true)
        {
            // A row is created before it is in the tree, and only inherits the shared ancestor's
            // value once it is, which does not always raise a change for the value it already had.
            grid.AttachedToVisualTree += OnGridAttached;
            Apply(grid);
        }
    }

    private static void OnGridAttached(object? sender, VisualTreeAttachmentEventArgs e) => Apply((Grid)sender!);

    private static void Apply(Grid grid)
    {
        if (!GetFollow(grid))
        {
            return;
        }

        var hidden = GetHidden(grid);
        var columns = grid.ColumnDefinitions;
        foreach (var column in columns)
        {
            switch (column.SharedSizeGroup)
            {
                case ModifiedGroup:
                    SetWidth(column, hidden.HasFlag(HiddenColumns.Modified), ListingColumnPlan.ModifiedWidth);
                    break;
                case SizeGroup:
                    SetWidth(column, hidden.HasFlag(HiddenColumns.Size), ListingColumnPlan.SizeWidth);
                    break;
                case ActionsGroup:
                    SetWidth(column, hidden.HasFlag(HiddenColumns.Actions), ListingColumnPlan.ActionsWidth);
                    break;
            }
        }

        foreach (var child in grid.Children)
        {
            var index = Grid.GetColumn(child);
            if (index < 0 || index >= columns.Count)
            {
                continue;
            }

            var group = columns[index].SharedSizeGroup;
            var hide = group switch
            {
                ModifiedGroup => hidden.HasFlag(HiddenColumns.Modified),
                SizeGroup => hidden.HasFlag(HiddenColumns.Size),
                ActionsGroup => hidden.HasFlag(HiddenColumns.Actions),
                _ => (bool?)null,
            };
            if (hide is { } value)
            {
                child.IsVisible = !value;
            }
        }
    }

    private static void SetWidth(ColumnDefinition column, bool hidden, double width)
    {
        var target = new GridLength(hidden ? 0 : ListingColumnPlan.Slot(width));
        if (column.Width != target)
        {
            column.Width = target;
        }
    }
}
