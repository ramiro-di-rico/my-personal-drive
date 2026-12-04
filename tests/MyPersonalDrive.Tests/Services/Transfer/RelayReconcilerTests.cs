using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Transfer;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

/// <summary>
/// <see cref="RelayReconciler"/>, row by row of its decision table (docs/archive/PLAN-CLOUD-TRANSFER.md §4.3).
/// The source hashes with SHA-256 and the destination with QuickXor, as Google Drive → OneDrive would:
/// the two never compare by content, only each against its own baseline.
/// </summary>
public class RelayReconcilerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NodeFingerprint Src(string path, string hash, long size = 10, DateTimeOffset? at = null)
        => new(path, false, size, at ?? T0, $"s-{path}", hash, RemoteHashAlgorithm.Sha256);

    private static NodeFingerprint Dst(string path, string hash, long size = 10, DateTimeOffset? at = null)
        => new(path, false, size, at ?? T0, $"d-{path}", hash, RemoteHashAlgorithm.QuickXor);

    private static NodeFingerprint Folder(string path) => new(path, true, null, T0, $"f-{path}", null);

    private static RelayBaselineEntry Row(NodeFingerprint source, NodeFingerprint destination)
        => new(source.RelativePath, source.IsFolder, source, destination);

    private static Dictionary<string, NodeFingerprint> Map(params NodeFingerprint[] nodes) => nodes.ToDictionary(n => n.RelativePath, StringComparer.Ordinal);

    private static Dictionary<string, RelayBaselineEntry> Baseline(params RelayBaselineEntry[] rows) => rows.ToDictionary(r => r.RelativePath, StringComparer.Ordinal);

    private static (RelayOperation Operation, string Path)[] Ops(RelayPlan plan) => plan.Actions.Select(a => (a.Operation, a.RelativePath)).ToArray();

    [Fact]
    public void ANewSourceFile_IsRelayed()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s1")), Map(), Baseline());

        var action = Assert.Single(plan.Actions);
        Assert.Equal((RelayOperation.Relay, "a.txt"), (action.Operation, action.RelativePath));
        Assert.False(action.ReplacesDestination);
    }

    [Fact]
    public void ADestinationCopyDeletedByHand_IsRestored()
        => Assert.Equal([(RelayOperation.Relay, "a.txt")],
            Ops(RelayReconciler.Reconcile(Map(Src("a.txt", "s1")), Map(), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))))));

    [Fact]
    public void NothingChanged_NothingHappens()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s1")), Map(Dst("a.txt", "d1")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))));

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void AChangedSource_IsRelayedOverTheDestination()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s2")), Map(Dst("a.txt", "d1")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(RelayOperation.Relay, action.Operation);
        Assert.True(action.ReplacesDestination);
    }

    [Fact]
    public void AChangedDestination_IsAConflict_AndNotOverwritten_EvenIfTheSourceChangedToo()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s2")), Map(Dst("a.txt", "d2")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))));

        Assert.Empty(plan.Actions);
        Assert.Equal(new RelayConflict("a.txt", RelayConflictReason.DestinationChangedOutside), Assert.Single(plan.Conflicts));
    }

    [Fact]
    public void AnUntrackedPairOfFiles_ThatMatchBySizeAndTime_IsAdopted_DespiteDifferentHashAlgorithms()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s1")), Map(Dst("a.txt", "d1", at: T0.AddSeconds(1))), Baseline());

        Assert.Equal([(RelayOperation.Adopt, "a.txt")], Ops(plan));
    }

    [Fact]
    public void AnUntrackedDestinationFile_ThatDiffers_IsAForeignFileConflict()
    {
        var plan = RelayReconciler.Reconcile(Map(Src("a.txt", "s1", size: 10)), Map(Dst("a.txt", "d1", size: 99)), Baseline());

        Assert.Empty(plan.Actions);
        Assert.Equal(RelayConflictReason.ForeignDestinationFile, Assert.Single(plan.Conflicts).Reason);
    }

    [Fact]
    public void ASourceFileRemoved_TrashesItsUnchangedDestinationCopy()
        => Assert.Equal([(RelayOperation.TrashDestination, "a.txt")],
            Ops(RelayReconciler.Reconcile(Map(), Map(Dst("a.txt", "d1")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))))));

    [Fact]
    public void ASourceFileRemoved_LeavesAChangedDestinationCopy_AsAConflict()
    {
        var plan = RelayReconciler.Reconcile(Map(), Map(Dst("a.txt", "d2")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))));

        Assert.Empty(plan.Actions);
        Assert.Equal(RelayConflictReason.DestinationChangedOutside, Assert.Single(plan.Conflicts).Reason);
    }

    [Fact]
    public void ASourceFileRemoved_WithoutMirroring_OnlyForgetsTheRow()
        => Assert.Equal([(RelayOperation.ClearBaseline, "a.txt")],
            Ops(RelayReconciler.Reconcile(Map(), Map(Dst("a.txt", "d1")), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))), mirrorDeletes: false)));

    [Fact]
    public void AFileThisPairNeverPutThere_IsLeftAlone()
    {
        var plan = RelayReconciler.Reconcile(Map(), Map(Dst("theirs.txt", "d1")), Baseline());

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void GoneFromBothSides_ForgetsTheRow()
        => Assert.Equal([(RelayOperation.ClearBaseline, "a.txt")],
            Ops(RelayReconciler.Reconcile(Map(), Map(), Baseline(Row(Src("a.txt", "s1"), Dst("a.txt", "d1"))))));

    [Fact]
    public void NewFolders_AreCreatedShallowFirst_BeforeAnyFileIsRelayed()
    {
        var plan = RelayReconciler.Reconcile(
            Map(Folder("a"), Folder("a/b"), Src("a/b/c.txt", "s1"), Src("top.txt", "s2")),
            Map(),
            Baseline());

        Assert.Equal(
            [(RelayOperation.CreateDestinationFolder, "a"), (RelayOperation.CreateDestinationFolder, "a/b"), (RelayOperation.Relay, "top.txt"), (RelayOperation.Relay, "a/b/c.txt")],
            Ops(plan));
    }

    [Fact]
    public void AnUntrackedFolderOnBothSides_IsAdopted()
        => Assert.Equal([(RelayOperation.Adopt, "a")], Ops(RelayReconciler.Reconcile(Map(Folder("a")), Map(Folder("a")), Baseline())));

    [Fact]
    public void AFolderRemovedFromTheSource_IsTrashedWhole_AndItsChildrenOnlyForgotten()
    {
        var file = Row(Src("a/x.txt", "s1"), Dst("a/x.txt", "d1"));
        var plan = RelayReconciler.Reconcile(
            Map(),
            Map(Folder("a"), Dst("a/x.txt", "d1")),
            Baseline(new RelayBaselineEntry("a", true, Folder("a"), Folder("a")), file));

        Assert.Equal([(RelayOperation.TrashDestination, "a"), (RelayOperation.ClearBaseline, "a/x.txt")], Ops(plan));
    }

    [Fact]
    public void AFolderRemovedFromTheSource_ThatHoldsSomethingForeign_IsKept_ButThisPairsOwnFilesInItAreTrashed()
    {
        var plan = RelayReconciler.Reconcile(
            Map(),
            Map(Folder("a"), Dst("a/mine.txt", "d1"), Dst("a/theirs.txt", "d9")),
            Baseline(new RelayBaselineEntry("a", true, Folder("a"), Folder("a")), Row(Src("a/mine.txt", "s1"), Dst("a/mine.txt", "d1"))));

        Assert.Equal([(RelayOperation.TrashDestination, "a/mine.txt")], Ops(plan));
        Assert.Equal(new RelayConflict("a", RelayConflictReason.ForeignContentInDeletedFolder), Assert.Single(plan.Conflicts));
    }

    [Fact]
    public void AFolderAgainstAFileAtOnePath_IsAConflict()
    {
        var plan = RelayReconciler.Reconcile(Map(Folder("a")), Map(Dst("a", "d1")), Baseline());

        Assert.Empty(plan.Actions);
        Assert.Equal(RelayConflictReason.ForeignDestinationFile, Assert.Single(plan.Conflicts).Reason);
    }

    [Fact]
    public void TrashGoesDeepestFirst()
    {
        var plan = RelayReconciler.Reconcile(
            Map(Folder("keep"), Dst("keep/x", "s")),
            Map(Folder("keep"), Dst("keep/x", "d1"), Dst("keep/deep/y", "d2"), Folder("keep/deep"), Dst("z", "d3")),
            Baseline(
                new RelayBaselineEntry("keep", true, Folder("keep"), Folder("keep")),
                Row(Src("keep/x", "s"), Dst("keep/x", "d1")),
                Row(Src("z", "s3"), Dst("z", "d3")),
                Row(Src("keep/deep/y", "s2"), Dst("keep/deep/y", "d2")),
                new RelayBaselineEntry("keep/deep", true, Folder("keep/deep"), Folder("keep/deep"))));

        Assert.Equal([(RelayOperation.TrashDestination, "keep/deep"), (RelayOperation.TrashDestination, "z"), (RelayOperation.ClearBaseline, "keep/deep/y")], Ops(plan));
    }
}
