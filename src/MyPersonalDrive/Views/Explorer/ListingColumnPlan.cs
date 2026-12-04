namespace MyPersonalDrive.Views.Explorer;

/// <summary>The listing columns that can be dropped when a listing gets narrow (decision D21).</summary>
[Flags]
internal enum HiddenColumns
{
    None = 0,
    Modified = 1,
    Actions = 2,
    Size = 4,
}

/// <summary>
/// Which columns of a listing fit at a given width (docs/archive/PLAN-UX-ROUND-6.md C3b, decision D21).
/// Pure arithmetic, no controls, so it is unit-tested on its own; <see cref="ListingColumns"/> is
/// what feeds it a width and applies the answer to the header and the rows.
///
/// The Name column never drops below <see cref="NameMinimumWidth"/>. As the listing narrows the
/// other columns go in a fixed order, Modified first, then Actions, then Size. Kind and Sync always
/// stay. The local listing has no Actions column, so its order is Modified, then Size.
///
/// Every width here is also written in Explorer/ListingHeader.axaml and the two row templates (a
/// first-frame default); <see cref="ListingColumns"/> overwrites those from these constants, so this
/// file is the source of truth and the markup numbers only have to be close.
/// </summary>
internal static class ListingColumnPlan
{
    /// <summary>The Kind glyph column.</summary>
    public const double KindWidth = 24;

    /// <summary>
    /// The smallest the Name column is allowed to get (D21). 160 px is about 22 characters of the
    /// 14 px row text, enough to tell two files apart.
    /// </summary>
    public const double NameMinimumWidth = 160;

    /// <summary>The gap between two columns. It is carried by the column to its right (see <see cref="Slot"/>).</summary>
    public const double ColumnGap = 8;

    /// <summary>The sync-state glyph column. Always shown.</summary>
    public const double SyncWidth = 46;

    /// <summary>
    /// Wide enough for "11/29/2026 10:08 AM" and "12/31/2026 12:59 PM" at 12.5 px Inter without a
    /// trailing ellipsis. Measured in the capture harness (Skia, Inter, the row's `secondary` style):
    /// the widest en timestamp, with the widest digits ("12/30/2026 10:00 PM"), is 127 px; es and it
    /// ("30/12/2026 22:00", "02/01/2026 03:04") are at most 108 px. 136 leaves about 9 px for a
    /// system font that is a little wider than Inter. It was 120, which clipped every en timestamp
    /// with a two-digit hour.
    /// </summary>
    public const double ModifiedWidth = 136;

    /// <summary>"1023.9 MB" at 12.5 px with room to spare, right-aligned.</summary>
    public const double SizeWidth = 76;

    /// <summary>Four 26 px row actions.</summary>
    public const double ActionsWidth = 124;

    /// <summary>The 16 px padding on each side of the cells.</summary>
    public const double RowPadding = 32;

    /// <summary>
    /// The width a column takes in the Grid: its own width plus the <see cref="ColumnGap"/> in front
    /// of it. The gap is part of the column, and not Grid.ColumnSpacing, because a hidden column has
    /// to take no space at all: a zero-width column still costs one ColumnSpacing, and a column
    /// definition cannot be removed without renumbering every cell.
    /// </summary>
    public static double Slot(double width) => ColumnGap + width;

    /// <summary>The narrowest the listing can be while Name keeps <see cref="NameMinimumWidth"/> and <paramref name="hidden"/> is hidden.</summary>
    public static double RequiredWidth(bool hasActions, HiddenColumns hidden)
    {
        // Padding, Kind, the gap after Kind, Name, then Sync, which is never hidden.
        var width = RowPadding + KindWidth + ColumnGap + NameMinimumWidth + Slot(SyncWidth);
        if (!hidden.HasFlag(HiddenColumns.Modified))
        {
            width += Slot(ModifiedWidth);
        }

        if (hasActions && !hidden.HasFlag(HiddenColumns.Actions))
        {
            width += Slot(ActionsWidth);
        }

        if (!hidden.HasFlag(HiddenColumns.Size))
        {
            width += Slot(SizeWidth);
        }

        return width;
    }

    /// <summary>
    /// The columns to hide at <paramref name="listingWidth"/>, the width the rows are laid out in.
    /// A width that is not known yet (0, negative, NaN) hides nothing.
    /// </summary>
    public static HiddenColumns Decide(double listingWidth, bool hasActions)
    {
        if (!(listingWidth > 0))
        {
            return HiddenColumns.None;
        }

        var hidden = HiddenColumns.None;
        foreach (var next in hasActions
                     ? new[] { HiddenColumns.Modified, HiddenColumns.Actions, HiddenColumns.Size }
                     : new[] { HiddenColumns.Modified, HiddenColumns.Size })
        {
            if (listingWidth >= RequiredWidth(hasActions, hidden))
            {
                break;
            }

            hidden |= next;
        }

        return hidden;
    }
}
