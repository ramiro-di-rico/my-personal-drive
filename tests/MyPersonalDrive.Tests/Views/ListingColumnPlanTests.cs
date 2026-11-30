using MyPersonalDrive.Views.Explorer;
using Xunit;

namespace MyPersonalDrive.Tests.Views;

/// <summary>
/// Decision D21 (task C3b): as a listing narrows its columns drop in a fixed order, Name never
/// gets less than 160 px while any other droppable column is still there, and Kind and Sync stay.
/// The thresholds are derived from the widths, so these tests spell the arithmetic out once with the
/// real numbers and then check the order and the edges, rather than restating the formula.
///
/// The expected column sets are written as the flags' values (Modified 1, Actions 2, Size 4), as ints,
/// because <see cref="HiddenColumns"/> is internal and a public test method cannot take it.
/// </summary>
public class ListingColumnPlanTests
{
    private const int Modified = (int)HiddenColumns.Modified;
    private const int Actions = (int)HiddenColumns.Actions;
    private const int Size = (int)HiddenColumns.Size;

    // 32 padding + 24 Kind + 8 gap + 160 Name + (8 + 46) Sync.
    private const double KindNameSync = 278;

    [Fact]
    public void TheMinimumListingWidth_WithOnlyKindNameAndSyncLeft_IsTheirWidthsPlusTheNameMinimum()
    {
        Assert.Equal(KindNameSync, ListingColumnPlan.RequiredWidth(hasActions: true, HiddenColumns.Modified | HiddenColumns.Actions | HiddenColumns.Size));
        Assert.Equal(KindNameSync, ListingColumnPlan.RequiredWidth(hasActions: false, HiddenColumns.Modified | HiddenColumns.Size));
    }

    /// <summary>
    /// The widest en timestamp ("12/30/2026 10:00 PM", widest digits) measures 127 px at 12.5 px Inter
    /// in the Skia capture harness. The headless test platform has a narrower stand-in font, so the
    /// layout tests cannot see a clipped timestamp; this pins the number they would have to.
    /// </summary>
    [Fact]
    public void TheModifiedColumn_IsWiderThanTheWidestMeasuredTimestamp()
        => Assert.True(ListingColumnPlan.ModifiedWidth >= 127 + 8);

    [Theory]
    [InlineData(1280, 0)]
    [InlineData(700, 0)]
    [InlineData(638, 0)]
    [InlineData(637.9, Modified)]
    [InlineData(520, Modified)]
    [InlineData(494, Modified)]
    [InlineData(493.9, Modified | Actions)]
    [InlineData(420, Modified | Actions)]
    [InlineData(362, Modified | Actions)]
    [InlineData(361.9, Modified | Actions | Size)]
    [InlineData(300, Modified | Actions | Size)]
    [InlineData(278, Modified | Actions | Size)]
    [InlineData(100, Modified | Actions | Size)]
    public void ACloudListing_DropsModified_ThenActions_ThenSize(double width, int expected)
        => Assert.Equal((HiddenColumns)expected, ListingColumnPlan.Decide(width, hasActions: true));

    [Theory]
    [InlineData(1280, 0)]
    [InlineData(506, 0)]
    [InlineData(505.9, Modified)]
    [InlineData(400, Modified)]
    [InlineData(362, Modified)]
    [InlineData(361.9, Modified | Size)]
    [InlineData(300, Modified | Size)]
    public void ALocalListing_HasNoActionsColumn_SoItDropsModified_ThenSize(double width, int expected)
        => Assert.Equal((HiddenColumns)expected, ListingColumnPlan.Decide(width, hasActions: false));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void AWidthThatIsNotKnownYet_HidesNothing(double width)
        => Assert.Equal(HiddenColumns.None, ListingColumnPlan.Decide(width, hasActions: true));

    [Fact]
    public void WhateverIsKept_LeavesNameItsMinimum_ForEveryWidthThatCanHoldIt()
    {
        foreach (var hasActions in new[] { true, false })
        {
            for (var width = KindNameSync; width <= 1000; width += 0.5)
            {
                var hidden = ListingColumnPlan.Decide(width, hasActions);
                Assert.True(
                    width >= ListingColumnPlan.RequiredWidth(hasActions, hidden),
                    $"At {width} px (actions: {hasActions}) the plan keeps columns that leave Name under {ListingColumnPlan.NameMinimumWidth} px.");
            }
        }
    }

    [Fact]
    public void AColumnIsOnlyHidden_WhenKeepingItWouldHaveBrokenTheNameMinimum()
    {
        // The other direction: nothing is dropped that did not have to be, so a wide pane is not
        // stripped for no reason. Checked at each step against the set one column richer.
        foreach (var hasActions in new[] { true, false })
        {
            for (var width = KindNameSync; width <= 1000; width += 0.5)
            {
                var hidden = ListingColumnPlan.Decide(width, hasActions);
                if (hidden == HiddenColumns.None)
                {
                    continue;
                }

                var oneColumnRicher = hidden switch
                {
                    HiddenColumns.Modified => HiddenColumns.None,
                    HiddenColumns.Modified | HiddenColumns.Actions => HiddenColumns.Modified,
                    HiddenColumns.Modified | HiddenColumns.Size when !hasActions => HiddenColumns.Modified,
                    _ => HiddenColumns.Modified | HiddenColumns.Actions,
                };
                Assert.True(
                    width < ListingColumnPlan.RequiredWidth(hasActions, oneColumnRicher),
                    $"At {width} px (actions: {hasActions}) {hidden} is hidden although {oneColumnRicher} fits.");
            }
        }
    }
}
