using System.Globalization;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Sync;

/// <summary>
/// One test per row of the decision table in docs/archive/PLAN-LOCAL-SYNC.md §5.2, per direction mode,
/// per docs/archive/PLAN-LOCAL-SYNC.md §10 ("non-negotiable"). Pure function, no IO: every test builds
/// three in-memory dictionaries and asserts on the resulting SyncPlan.
/// </summary>
public class SyncReconcilerTests
{
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-07-31T18:00:00Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-01-02T00:00:00Z", CultureInfo.InvariantCulture);

    private static NodeFingerprint FileFp(string path, long size = 100, string? hash = "hash-a", DateTimeOffset? modifiedAt = null)
        => new(path, false, size, modifiedAt ?? T0, null, hash);

    private static NodeFingerprint FolderFp(string path)
        => new(path, true, null, null, null, null);

    private static SyncBaselineEntry BaselineOf(string path, bool isFolder, NodeFingerprint? localAtSync, NodeFingerprint? remoteAtSync)
        => new(path, isFolder, localAtSync, remoteAtSync);

    private static Dictionary<string, NodeFingerprint> Map(params NodeFingerprint[] items)
        => items.ToDictionary(i => i.RelativePath);

    private static Dictionary<string, SyncBaselineEntry> BaselineMap(params SyncBaselineEntry[] items)
        => items.ToDictionary(i => i.RelativePath);

    private static readonly Dictionary<string, NodeFingerprint> Empty = new();
    private static readonly Dictionary<string, SyncBaselineEntry> NoBaseline = new();

    private static SyncPlan Reconcile(
        SyncDirection direction,
        Dictionary<string, NodeFingerprint>? local = null,
        Dictionary<string, NodeFingerprint>? remote = null,
        Dictionary<string, SyncBaselineEntry>? baseline = null,
        ConflictPolicy policy = ConflictPolicy.Ask,
        bool mirrorDeletes = true,
        bool protectForeignDestinationFiles = false)
        => SyncReconciler.Reconcile(pairId: 1, direction, policy, local ?? Empty, remote ?? Empty, baseline ?? NoBaseline, Timestamp,
            mirrorDeletes: mirrorDeletes, protectForeignDestinationFiles: protectForeignDestinationFiles);

    // ---- TwoWay: row by row from §5.2 ----

    [Fact]
    public void TwoWay_BothNew_NoBaseline_Identical_UpdatesBaselineOnly()
    {
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.TwoWay, Map(fp), Map(fp with { }));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UpdateBaselineOnly, action.Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void TwoWay_BothNew_NoBaseline_Differing_IsConflict()
    {
        var plan = Reconcile(SyncDirection.TwoWay,
            Map(FileFp("a.txt", hash: "hash-local")),
            Map(FileFp("a.txt", hash: "hash-remote")));

        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(ConflictReason.BothAppearedDiffering, conflict.Reason);
        Assert.Empty(plan.Actions); // default policy Ask -> no auto action
    }

    [Fact]
    public void TwoWay_NewLocalFile_NoBaseline_Uploads()
    {
        var plan = Reconcile(SyncDirection.TwoWay, local: Map(FileFp("a.txt")));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, action.Operation);
    }

    [Fact]
    public void TwoWay_NewLocalFolder_NoBaseline_CreatesRemoteFolder()
    {
        var plan = Reconcile(SyncDirection.TwoWay, local: Map(FolderFp("Photos")));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.CreateRemoteFolder, action.Operation);
    }

    [Fact]
    public void TwoWay_NewRemoteFile_NoBaseline_Downloads()
    {
        var plan = Reconcile(SyncDirection.TwoWay, remote: Map(FileFp("a.txt")));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.DownloadFile, action.Operation);
    }

    [Fact]
    public void TwoWay_NewRemoteFolder_NoBaseline_CreatesLocalFolder()
    {
        var plan = Reconcile(SyncDirection.TwoWay, remote: Map(FolderFp("Photos")));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.CreateLocalFolder, action.Operation);
    }

    [Fact]
    public void TwoWay_BothPresent_Unchanged_NoAction()
    {
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.TwoWay, Map(fp), Map(fp), BaselineMap(BaselineOf("a.txt", false, fp, fp)));

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    /// <summary>
    /// docs/PLAN-CLOUD-PROVIDERS.md P3/R2: a hash comparison is only meaningful when both sides
    /// were produced by the same algorithm. Same size and mtime as the baseline, but the current
    /// fingerprint's hash string doesn't match the baseline's — which would look like "changed"
    /// (and enqueue a needless upload) if the reconciler trusted it, but the two were computed
    /// with different algorithms so the mismatch is expected and meaningless. The guard must fall
    /// back to size+mtime, which agree, and correctly conclude nothing changed.
    /// </summary>
    [Fact]
    public void TwoWay_LocalHashAlgorithmDiffersFromBaseline_ButSizeAndMtimeAgree_NoAction()
    {
        var remoteFp = FileFp("a.txt");
        var baselineLocalFp = new NodeFingerprint("a.txt", false, 100, T0, null, "sha1-digest", RemoteHashAlgorithm.Sha1);
        var currentLocalFp = new NodeFingerprint("a.txt", false, 100, T0, null, "quickxor-digest", RemoteHashAlgorithm.QuickXor);

        var plan = Reconcile(SyncDirection.TwoWay, Map(currentLocalFp), Map(remoteFp),
            BaselineMap(BaselineOf("a.txt", false, baselineLocalFp, remoteFp)));

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    /// <summary>
    /// Regression test for the P1-P5 adversarial review: <see cref="RemoteHashAlgorithm.None"/>
    /// means "no algorithm" — as meaningless for the mismatch check as a missing (null) tag — so
    /// pairing it with a known algorithm must NOT be treated as a mismatch. Both sides appear new
    /// (no baseline), so the reconciler compares local directly against remote; deliberately
    /// different mtimes mean the only way this test passes is if the equal hash strings were
    /// actually trusted, not if the guard fell through to comparing mtimes instead.
    /// </summary>
    [Fact]
    public void TwoWay_BothNew_OneSideTaggedNone_IsNotTreatedAsAnAlgorithmMismatch()
    {
        var localFp = new NodeFingerprint("a.txt", false, 100, T0, null, "hash-a", RemoteHashAlgorithm.Sha1);
        var remoteFp = new NodeFingerprint("a.txt", false, 100, T1, null, "hash-a", RemoteHashAlgorithm.None);

        var plan = Reconcile(SyncDirection.TwoWay, Map(localFp), Map(remoteFp));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UpdateBaselineOnly, action.Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void TwoWay_LocalChangedOnly_Uploads()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var localFp = FileFp("a.txt", hash: "hash-new");
        var plan = Reconcile(SyncDirection.TwoWay, Map(localFp), Map(baselineFp), BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, action.Operation);
    }

    [Fact]
    public void TwoWay_RemoteChangedOnly_Downloads()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var remoteFp = FileFp("a.txt", hash: "hash-new");
        var plan = Reconcile(SyncDirection.TwoWay, Map(baselineFp), Map(remoteFp), BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.DownloadFile, action.Operation);
    }

    [Fact]
    public void TwoWay_BothChanged_Ask_ConflictWithNoAction()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var localFp = FileFp("a.txt", hash: "hash-local");
        var remoteFp = FileFp("a.txt", hash: "hash-remote");
        var plan = Reconcile(SyncDirection.TwoWay, Map(localFp), Map(remoteFp), BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)), ConflictPolicy.Ask);

        Assert.Empty(plan.Actions);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(ConflictReason.BothChanged, conflict.Reason);
    }

    [Fact]
    public void TwoWay_BothChanged_PreferLocal_Uploads()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var plan = Reconcile(SyncDirection.TwoWay,
            Map(FileFp("a.txt", hash: "hash-local")), Map(FileFp("a.txt", hash: "hash-remote")),
            BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)), ConflictPolicy.PreferLocal);

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, action.Operation);
        Assert.Single(plan.Conflicts); // still recorded, just auto-resolved
    }

    [Fact]
    public void TwoWay_BothChanged_PreferRemote_Downloads()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var plan = Reconcile(SyncDirection.TwoWay,
            Map(FileFp("a.txt", hash: "hash-local")), Map(FileFp("a.txt", hash: "hash-remote")),
            BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)), ConflictPolicy.PreferRemote);

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.DownloadFile, action.Operation);
    }

    [Fact]
    public void TwoWay_BothChanged_KeepBoth_ProducesRenamedSecondaryPath()
    {
        var baselineFp = FileFp("docs/a.txt", hash: "hash-old");
        var plan = Reconcile(SyncDirection.TwoWay,
            Map(FileFp("docs/a.txt", hash: "hash-local")), Map(FileFp("docs/a.txt", hash: "hash-remote")),
            BaselineMap(BaselineOf("docs/a.txt", false, baselineFp, baselineFp)), ConflictPolicy.KeepBoth);

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.ResolveConflictKeepBoth, action.Operation);
        Assert.Equal("docs/a.txt", action.RelativePath);
        Assert.Equal("docs/a (local conflict 2026-07-31 18-00-00).txt", action.SecondaryPath);
    }

    [Fact]
    public void TwoWay_DeletedRemotely_LocalUnchanged_DeletesLocal()
    {
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.TwoWay, Map(fp), baseline: BaselineMap(BaselineOf("a.txt", false, fp, fp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.DeleteLocal, action.Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void TwoWay_DeletedRemotely_LocalChanged_ReUploadsAndFlagsConflict()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var localFp = FileFp("a.txt", hash: "hash-new");
        var plan = Reconcile(SyncDirection.TwoWay, Map(localFp), baseline: BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, action.Operation);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(ConflictReason.RemoteDeletedLocalChanged, conflict.Reason);
    }

    [Fact]
    public void TwoWay_DeletedRemotely_LocalChanged_ReUploads_RegardlessOfPolicy()
    {
        // This branch is auto-resolved, not gated by ConflictPolicy (see §5.2) — verify with a
        // policy that would otherwise mean "do nothing" (Ask).
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var localFp = FileFp("a.txt", hash: "hash-new");
        var plan = Reconcile(SyncDirection.TwoWay, Map(localFp), baseline: BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)), policy: ConflictPolicy.Ask);

        Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, plan.Actions[0].Operation);
    }

    [Fact]
    public void TwoWay_DeletedLocally_RemoteUnchanged_TrashesRemote()
    {
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.TwoWay, remote: Map(fp), baseline: BaselineMap(BaselineOf("a.txt", false, fp, fp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.TrashRemote, action.Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void TwoWay_DeletedLocally_RemoteChanged_ReDownloadsAndFlagsConflict()
    {
        var baselineFp = FileFp("a.txt", hash: "hash-old");
        var remoteFp = FileFp("a.txt", hash: "hash-new");
        var plan = Reconcile(SyncDirection.TwoWay, remote: Map(remoteFp), baseline: BaselineMap(BaselineOf("a.txt", false, baselineFp, baselineFp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.DownloadFile, action.Operation);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(ConflictReason.LocalDeletedRemoteChanged, conflict.Reason);
    }

    [Fact]
    public void TwoWay_DeletedOnBothSides_ClearsBaseline()
    {
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.TwoWay, baseline: BaselineMap(BaselineOf("a.txt", false, fp, fp)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.ClearBaseline, action.Operation);
    }

    [Fact]
    public void TwoWay_Folders_AreNeverContentConflicted_EvenWithDivergentTimestamps()
    {
        // Folders carry no hash and their mtime shifts whenever a child changes — the
        // reconciler must not treat that as a "both changed" conflict.
        var baselineFolder = new SyncBaselineEntry("Photos", true,
            new NodeFingerprint("Photos", true, null, T0, null, null),
            new NodeFingerprint("Photos", true, null, T0, null, null));
        var localFolder = new NodeFingerprint("Photos", true, null, T1, null, null);
        var remoteFolder = new NodeFingerprint("Photos", true, null, T1.AddDays(1), null, null);

        var plan = Reconcile(SyncDirection.TwoWay, Map(localFolder), Map(remoteFolder), BaselineMap(baselineFolder));

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void TwoWay_MtimeWithinTolerance_NoHash_IsNotAChange()
    {
        var baseline = FileFp("a.txt", hash: null, modifiedAt: T0);
        var localOnly = FileFp("a.txt", hash: null, modifiedAt: T0.AddSeconds(1));

        var plan = Reconcile(SyncDirection.TwoWay, Map(localOnly), Map(baseline), BaselineMap(BaselineOf("a.txt", false, baseline, baseline)));

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void TwoWay_MtimeBeyondTolerance_NoHash_IsAChange()
    {
        var baseline = FileFp("a.txt", hash: null, modifiedAt: T0);
        var localChanged = FileFp("a.txt", hash: null, modifiedAt: T0.AddSeconds(10));

        var plan = Reconcile(SyncDirection.TwoWay, Map(localChanged), Map(baseline), BaselineMap(BaselineOf("a.txt", false, baseline, baseline)));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.UploadFile, action.Operation);
    }

    // ---- One-way: RemoteToLocal ----

    [Fact]
    public void RemoteToLocal_NewRemoteFile_Downloads()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, remote: Map(FileFp("a.txt")));

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void RemoteToLocal_NewRemoteFolder_CreatesLocalFolder()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, remote: Map(FolderFp("Photos")));

        Assert.Equal(SyncOperation.CreateLocalFolder, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void RemoteToLocal_RemovedFromRemote_DeletesLocal()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, local: Map(FileFp("a.txt")));

        Assert.Equal(SyncOperation.DeleteLocal, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void RemoteToLocal_Unchanged_TransfersNothing_ButRecordsTheBaselineItIsMissing()
    {
        // Was `Assert.Empty`. Equal sides with no baseline row now emit UpdateBaselineOnly, the
        // same as the two-way table's `✓ ✓ ✗` row: without it a pair that predates
        // SyncExecutor.KeepsBaseline would never write a row for a tree it has nothing left to
        // transfer in, and every item in it would keep drawing the NotSynced badge. Still no
        // transfer, which is what this row of the table is really about.
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.RemoteToLocal, Map(fp), Map(fp));

        Assert.Equal(SyncOperation.UpdateBaselineOnly, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void RemoteToLocal_Unchanged_WithTheBaselineAlreadyRecorded_DoesNothingAtAll()
    {
        // The other half: the backfill above is a one-off, not a per-run item. Once the row exists
        // a settled pair plans nothing.
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.RemoteToLocal, Map(fp), Map(fp),
            BaselineMap(BaselineOf("a.txt", false, fp, fp)));

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void RemoteToLocal_Unchanged_OnAProtectedPair_LeavesTheForeignFileUnclaimed()
    {
        // A shared pair reads "no baseline row" as "another pair put this here". Recording one
        // because the file currently happens to be byte-identical would hand ownership over and
        // silently drop the protection the next time it diverges, so the backfill skips these
        // pairs — they are not the ones that were missing rows anyway.
        var fp = FileFp("a.txt");
        var plan = Reconcile(SyncDirection.RemoteToLocal, Map(fp), Map(fp), protectForeignDestinationFiles: true);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void RemoteToLocal_RemoteChanged_OverwritesLocal_NoBaselineNeeded()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "hash-old-local")),
            remote: Map(FileFp("a.txt", hash: "hash-new-remote")));

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void RemoteToLocal_NeitherSideHasIt_NoAction()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void RemoteToLocal_RemovedFromRemote_WithMirrorDeletesOff_KeepsLocal()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, local: Map(FileFp("a.txt")), mirrorDeletes: false);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void RemoteToLocal_GoneFromBothSides_ClearsTheBaselineRow()
    {
        // One-way pairs keep a baseline now (SyncExecutor.KeepsBaseline), so they need the last row
        // of §5.2's table as much as TwoWay does. Without it the row for a path deleted everywhere
        // would outlive the file for the life of the pair, and SyncStatusIndex would keep answering
        // about it.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            baseline: BaselineMap(BaselineOf("a.txt", false, FileFp("a.txt"), FileFp("a.txt"))));

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.ClearBaseline, action.Operation);
        Assert.Equal("a.txt", action.RelativePath);
    }

    [Fact]
    public void RemoteToLocal_WithABaselineButNoProtection_DecidesExactlyAsItDidWithout()
    {
        // The guarantee that made giving every pair a baseline safe: outside the
        // protectForeignDestinationFiles branch, ReconcileOneWay never reads the baseline, so an
        // unshared pair's plan must not shift now that the rows exist. A stale baseline claiming
        // the local copy is current does not stop the authoritative remote from overwriting it.
        var remote = FileFp("a.txt", hash: "hash-new", modifiedAt: T1);
        var local = FileFp("a.txt", hash: "hash-old");

        var withBaseline = Reconcile(SyncDirection.RemoteToLocal, Map(local), Map(remote),
            BaselineMap(BaselineOf("a.txt", false, local, local)));
        var without = Reconcile(SyncDirection.RemoteToLocal, Map(local), Map(remote));

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(withBaseline.Actions).Operation);
        Assert.Equal(
            without.Actions.Select(a => (a.Operation, a.RelativePath)),
            withBaseline.Actions.Select(a => (a.Operation, a.RelativePath)));
        Assert.Empty(withBaseline.Conflicts);
    }

    [Fact]
    public void RemoteToLocal_NeverTouchesRemote()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, local: Map(FileFp("orphan.txt")));

        Assert.DoesNotContain(plan.Actions, a => a.Operation is SyncOperation.UploadFile or SyncOperation.TrashRemote or SyncOperation.CreateRemoteFolder);
    }

    // ---- One-way on a shared local folder: foreign destination files (§12) ----
    //
    // Two providers mirroring into one folder. Without protection each pair sees the other's
    // same-named file as a stale destination and overwrites it, every run, forever. The baseline
    // is what says "I wrote this"; a file with no row belongs to something else.

    [Fact]
    public void SharedFolder_ADifferingLocalFileThisPairNeverWrote_IsAConflictNotAnOverwrite()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "theirs")),
            remote: Map(FileFp("a.txt", hash: "mine")),
            protectForeignDestinationFiles: true);

        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal(ConflictReason.ForeignDestinationFile, conflict.Reason);
        Assert.Equal("a.txt", conflict.RelativePath);
        // Ask is the default policy: nothing is done to the file until the user decides.
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void SharedFolder_AFileThisPairDidWrite_IsStillUpdatedNormally()
    {
        // The baseline row is the whole difference from the test above — this is the pair's own
        // file, and a mirror that stopped updating its own files would be broken.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "old")),
            remote: Map(FileFp("a.txt", hash: "new")),
            baseline: BaselineMap(BaselineOf("a.txt", false, FileFp("a.txt", hash: "old"), FileFp("a.txt", hash: "old"))),
            protectForeignDestinationFiles: true);

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_AnIdenticalFileFromBothProviders_IsLeftAloneWithoutAConflict()
    {
        // Both providers hold the same bytes: there is nothing to disagree about, so this must not
        // be reported as a conflict for the user to resolve.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "same")),
            remote: Map(FileFp("a.txt", hash: "same")),
            protectForeignDestinationFiles: true);

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_APathOnlyThisProviderHas_IsDownloadedWithNoConflict()
    {
        // Protection is about not overwriting; there is nothing at the destination to overwrite.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            remote: Map(FileFp("only-mine.txt")),
            protectForeignDestinationFiles: true);

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_PreferRemote_LetsTheSourceWin_ForADownloadPair()
    {
        // The policy is read as a statement about sides: for a RemoteToLocal pair the remote *is*
        // the source, so "prefer remote" means overwrite the foreign file.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "theirs")),
            remote: Map(FileFp("a.txt", hash: "mine")),
            policy: ConflictPolicy.PreferRemote,
            protectForeignDestinationFiles: true);

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
        Assert.Single(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_PreferLocal_KeepsTheForeignFile_ForADownloadPair()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "theirs")),
            remote: Map(FileFp("a.txt", hash: "mine")),
            policy: ConflictPolicy.PreferLocal,
            protectForeignDestinationFiles: true);

        Assert.Empty(plan.Actions);
        Assert.Single(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_KeepBoth_MovesTheForeignFileAsideAndBringsTheSourcesCopy()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "theirs")),
            remote: Map(FileFp("a.txt", hash: "mine")),
            policy: ConflictPolicy.KeepBoth,
            protectForeignDestinationFiles: true);

        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.ResolveConflictKeepBoth);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DownloadFile);
        Assert.Single(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_ADownloadPair_StillNeverTouchesTheRemote_WhateverThePolicy()
    {
        // The one invariant that must survive the new conflict path: resolving it must never write
        // to the cloud, whichever policy is set. RemoteToLocal exists precisely to rule that out.
        foreach (var policy in Enum.GetValues<ConflictPolicy>())
        {
            var plan = Reconcile(SyncDirection.RemoteToLocal,
                local: Map(FileFp("a.txt", hash: "theirs")),
                remote: Map(FileFp("a.txt", hash: "mine")),
                policy: policy,
                protectForeignDestinationFiles: true);

            Assert.DoesNotContain(plan.Actions, a =>
                a.Operation is SyncOperation.UploadFile or SyncOperation.TrashRemote or SyncOperation.CreateRemoteFolder);
        }
    }

    [Fact]
    public void SharedFolder_AnUploadPair_ProtectsTheRemoteSideTheSameWay_AndNeverTouchesLocal()
    {
        // Symmetric: for LocalToRemote the destination is the remote, so a remote file this pair
        // never uploaded is the foreign one. "Prefer local" is the source here, hence the upload.
        //
        // The reconciler treats both directions alike because it costs nothing to; note that
        // SyncExecutor.NeedsForeignFileProtection currently only switches this on for download
        // pairs, since only they write into the shared *local* folder. This pins the mechanism, so
        // that widening it later is a one-line change with its behavior already covered.
        var plan = Reconcile(SyncDirection.LocalToRemote,
            local: Map(FileFp("a.txt", hash: "mine")),
            remote: Map(FileFp("a.txt", hash: "theirs")),
            policy: ConflictPolicy.PreferLocal,
            protectForeignDestinationFiles: true);

        Assert.Equal(SyncOperation.UploadFile, Assert.Single(plan.Actions).Operation);
        Assert.Single(plan.Conflicts);
        Assert.DoesNotContain(plan.Actions, a => a.Operation is SyncOperation.DownloadFile or SyncOperation.DeleteLocal);
    }

    [Fact]
    public void WithoutTheFlag_AForeignFileIsOverwrittenExactlyAsBefore()
    {
        // The regression guard for every pair that owns its folder alone: protection is opt-in per
        // pair, and a pair without it must behave byte for byte as it did before the flag existed.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("a.txt", hash: "theirs")),
            remote: Map(FileFp("a.txt", hash: "mine")),
            protectForeignDestinationFiles: false);

        Assert.Equal(SyncOperation.DownloadFile, Assert.Single(plan.Actions).Operation);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void SharedFolder_DeletesAreStillGovernedByMirrorDeletesAlone()
    {
        // Protection is about overwriting, not deleting: with mirrorDeletes off a source-less
        // destination file is left alone and is not a conflict either.
        var plan = Reconcile(SyncDirection.RemoteToLocal,
            local: Map(FileFp("theirs.txt")),
            mirrorDeletes: false,
            protectForeignDestinationFiles: true);

        Assert.Empty(plan.Actions);
        Assert.Empty(plan.Conflicts);
    }

    // ---- One-way: LocalToRemote (mirror image) ----

    [Fact]
    public void LocalToRemote_NewLocalFile_Uploads()
    {
        var plan = Reconcile(SyncDirection.LocalToRemote, local: Map(FileFp("a.txt")));

        Assert.Equal(SyncOperation.UploadFile, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void LocalToRemote_RemovedLocally_TrashesRemote()
    {
        var plan = Reconcile(SyncDirection.LocalToRemote, remote: Map(FileFp("a.txt")));

        Assert.Equal(SyncOperation.TrashRemote, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void LocalToRemote_RemovedLocally_WithMirrorDeletesOff_KeepsRemote()
    {
        var plan = Reconcile(SyncDirection.LocalToRemote, remote: Map(FileFp("a.txt")), mirrorDeletes: false);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void LocalToRemote_WithMirrorDeletesOff_StillUploadsNewLocalFiles()
    {
        // Turning off the mirror only opts out of destination-only deletes — it must not become a
        // no-op for the direction's actual job.
        var plan = Reconcile(SyncDirection.LocalToRemote, local: Map(FileFp("a.txt")), mirrorDeletes: false);

        Assert.Equal(SyncOperation.UploadFile, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void LocalToRemote_NeverTouchesLocal()
    {
        var plan = Reconcile(SyncDirection.LocalToRemote, remote: Map(FileFp("orphan.txt")));

        Assert.DoesNotContain(plan.Actions, a => a.Operation is SyncOperation.DownloadFile or SyncOperation.DeleteLocal or SyncOperation.CreateLocalFolder);
    }

    // ---- Execution order (§5.3) ----

    [Fact]
    public void Plan_OrdersCreatesBeforeTransfersBeforeDeletesBeforeBaseline()
    {
        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask,
            local: Map(FileFp("new.txt"), FileFp("stale.txt")),
            remote: Map(FolderFp("NewFolder")),
            baseline: BaselineMap(
                BaselineOf("stale.txt", false, FileFp("stale.txt"), FileFp("stale.txt")),
                BaselineOf("gone-both.txt", false, FileFp("gone-both.txt"), FileFp("gone-both.txt"))),
            conflictTimestamp: Timestamp);

        var operations = plan.Actions.Select(a => a.Operation).ToList();
        var createIndex = operations.IndexOf(SyncOperation.CreateLocalFolder);
        var transferIndex = operations.IndexOf(SyncOperation.UploadFile);
        var deleteIndex = operations.IndexOf(SyncOperation.DeleteLocal);
        var baselineIndex = operations.IndexOf(SyncOperation.ClearBaseline);

        Assert.True(createIndex < transferIndex);
        Assert.True(transferIndex < deleteIndex);
        Assert.True(deleteIndex < baselineIndex);
    }

    [Fact]
    public void Plan_OrdersFolderCreation_ShallowestFirst()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, remote: Map(
            FolderFp("a/b/c"),
            FolderFp("a"),
            FolderFp("a/b")));

        Assert.Equal(["a", "a/b", "a/b/c"], plan.Actions.Select(a => a.RelativePath));
    }

    [Fact]
    public void Plan_OrdersDeletes_DeepestFirst()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, local: Map(
            FileFp("a/b/c.txt"),
            FileFp("a/b.txt")));

        Assert.Equal(["a/b/c.txt", "a/b.txt"], plan.Actions.Select(a => a.RelativePath));
    }

    // ---- Stats ----

    [Fact]
    public void Stats_CountsFilesFoldersAndBytes()
    {
        var plan = Reconcile(SyncDirection.RemoteToLocal, remote: Map(
            FileFp("a.txt", size: 100),
            FileFp("b.txt", size: 200),
            FolderFp("Photos")));

        Assert.Equal(2, plan.Stats.FilesToDownload);
        Assert.Equal(1, plan.Stats.FoldersToCreateLocally);
        Assert.Equal(300, plan.Stats.BytesToDownload);
        Assert.Equal(0, plan.Stats.Conflicts);
    }

    [Fact]
    public void Stats_CountsConflicts()
    {
        var plan = Reconcile(SyncDirection.TwoWay,
            Map(FileFp("a.txt", hash: "hash-local")),
            Map(FileFp("a.txt", hash: "hash-remote")));

        Assert.Equal(1, plan.Stats.Conflicts);
    }

    // ---- F5: remote move detection (§11, keyed on the verified `uid` from Appendix A #3) ----

    /// <summary>A remote fingerprint carrying a uid, which is what move detection correlates on.</summary>
    private static NodeFingerprint RemoteFp(string path, string nodeId, long size = 100, string hash = "hash-a")
        => new(path, false, size, T0, nodeId, hash);

    /// <summary>
    /// The canonical setup: 'old/x.pdf' was in sync, and the remote side has since moved that exact
    /// node (same uid, same content) to 'new/x.pdf'.
    /// </summary>
    private static SyncPlan ReconcileAfterRemoteMove(
        string oldPath = "old/x.pdf",
        string newPath = "new/x.pdf",
        NodeFingerprint? localOverride = null,
        NodeFingerprint? remoteOverride = null,
        string movedHash = "hash-a",
        Dictionary<string, NodeFingerprint>? extraLocal = null)
    {
        var local = Map(localOverride ?? FileFp(oldPath));
        if (extraLocal is not null)
        {
            foreach (var (k, v) in extraLocal)
            {
                local[k] = v;
            }
        }

        var remote = Map(remoteOverride ?? RemoteFp(newPath, "uid-1", hash: movedHash));
        var baseline = BaselineMap(BaselineOf(oldPath, false, FileFp(oldPath), RemoteFp(oldPath, "uid-1")));
        return SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);
    }

    [Fact]
    public void RemoteMove_BecomesALocalMove_NotADeletePlusDownload()
    {
        var plan = ReconcileAfterRemoteMove();

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.RenameLocal, action.Operation);
        Assert.Equal("old/x.pdf", action.RelativePath);
        Assert.Equal("new/x.pdf", action.SecondaryPath);
        Assert.Equal(1, plan.Stats.FilesToMoveLocally);
        Assert.Equal(0, plan.Stats.FilesToDownload);
        Assert.Equal(0, plan.Stats.ToDeleteLocal);
        Assert.Equal(0, plan.Stats.BytesToDownload);
    }

    [Fact]
    public void ARemoteRenameInPlace_IsAlsoJustALocalMove()
    {
        var plan = ReconcileAfterRemoteMove(oldPath: "notes.txt", newPath: "notes-final.txt");

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.RenameLocal, action.Operation);
        Assert.Equal("notes-final.txt", action.SecondaryPath);
    }

    [Fact]
    public void AMovedFileWhoseContentAlsoChanged_FallsBackToTheOrdinaryTransfer()
    {
        // A move plus an edit isn't worth a special case: let the table download the new content.
        var plan = ReconcileAfterRemoteMove(movedHash: "hash-edited");

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DownloadFile && a.RelativePath == "new/x.pdf");
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DeleteLocal && a.RelativePath == "old/x.pdf");
    }

    [Fact]
    public void AMoveIsRefused_WhenTheLocalFileWasEditedMeanwhile()
    {
        // Moving it would silently discard the local edit, so the table's conflict/upload path wins.
        var plan = ReconcileAfterRemoteMove(localOverride: FileFp("old/x.pdf", size: 999, hash: "hash-local-edit"));

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
    }

    [Fact]
    public void AMoveIsRefused_WhenSomethingAlreadyOccupiesTheDestination()
    {
        // Moving onto it would destroy an unrelated local file.
        var plan = ReconcileAfterRemoteMove(
            extraLocal: new Dictionary<string, NodeFingerprint> { ["new/x.pdf"] = FileFp("new/x.pdf", hash: "hash-other") });

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
    }

    [Fact]
    public void AMoveIsRefused_WhenTheLocalFileIsAlreadyGone()
    {
        var local = new Dictionary<string, NodeFingerprint>();
        var remote = Map(RemoteFp("new/x.pdf", "uid-1"));
        var baseline = BaselineMap(BaselineOf("old/x.pdf", false, FileFp("old/x.pdf"), RemoteFp("old/x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DownloadFile);
    }

    [Fact]
    public void AmbiguousIdentity_RefusesToGuess()
    {
        // Two remote nodes reporting the same uid: there is no correct answer to "where did it go",
        // so §11.3's rule applies — fall back rather than pick one.
        var local = Map(FileFp("old/x.pdf"));
        var remote = Map(RemoteFp("new/x.pdf", "uid-1"), RemoteFp("other/x.pdf", "uid-1"));
        var baseline = BaselineMap(BaselineOf("old/x.pdf", false, FileFp("old/x.pdf"), RemoteFp("old/x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
    }

    [Fact]
    public void AFileStillAtItsOldPath_IsNotAMove()
    {
        var local = Map(FileFp("x.pdf"));
        var remote = Map(RemoteFp("x.pdf", "uid-1"));
        var baseline = BaselineMap(BaselineOf("x.pdf", false, FileFp("x.pdf"), RemoteFp("x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void AGenuineRemoteDeletion_IsStillADeletion()
    {
        // No node anywhere carries the old uid, so it was deleted rather than moved.
        var local = Map(FileFp("x.pdf"));
        var remote = new Dictionary<string, NodeFingerprint>();
        var baseline = BaselineMap(BaselineOf("x.pdf", false, FileFp("x.pdf"), RemoteFp("x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.Equal(SyncOperation.DeleteLocal, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void MoveDetectionNeedsABaseline_SoOneWayMirrorsStillTransfer()
    {
        // A RemoteToLocal pair keeps no baseline by design, so there is no identity to correlate
        // against and it correctly falls back to delete+download.
        var local = Map(FileFp("old/x.pdf"));
        var remote = Map(RemoteFp("new/x.pdf", "uid-1"));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.RemoteToLocal, ConflictPolicy.Ask, local, remote, NoBaseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameLocal);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DownloadFile);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.DeleteLocal);
    }

    [Fact]
    public void AMovedFileIsMovedBeforeDeletionsRun()
    {
        // Ordering matters: a delete band running first could remove the very file being moved.
        var local = Map(FileFp("old/x.pdf"), FileFp("doomed.txt", hash: "hash-doomed"));
        var remote = Map(RemoteFp("new/x.pdf", "uid-1"));
        var baseline = BaselineMap(
            BaselineOf("old/x.pdf", false, FileFp("old/x.pdf"), RemoteFp("old/x.pdf", "uid-1")),
            BaselineOf("doomed.txt", false, FileFp("doomed.txt", hash: "hash-doomed"), RemoteFp("doomed.txt", "uid-2", hash: "hash-doomed")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        var moveIndex = plan.Actions.ToList().FindIndex(a => a.Operation == SyncOperation.RenameLocal);
        var deleteIndex = plan.Actions.ToList().FindIndex(a => a.Operation == SyncOperation.DeleteLocal);
        Assert.True(moveIndex >= 0 && deleteIndex >= 0);
        Assert.True(moveIndex < deleteIndex, "the move must be planned before any deletion");
    }

    // ---- F5/B4: local move detection (§11.3's content match, no local id available) ----

    /// <summary>
    /// 'old/x.pdf' was in sync; the user has since moved that file to 'new/x.pdf' locally. The
    /// destination carries the hash the executor computed for it (the scanner is stat-only).
    /// </summary>
    private static SyncPlan ReconcileAfterLocalMove(
        string oldPath = "old/x.pdf",
        string newPath = "new/x.pdf",
        long size = 100,
        string movedHash = "hash-a",
        NodeFingerprint? remoteOverride = null,
        Dictionary<string, NodeFingerprint>? extraRemote = null,
        Dictionary<string, NodeFingerprint>? extraLocal = null)
    {
        var local = Map(new NodeFingerprint(newPath, false, size, T1, null, movedHash));
        if (extraLocal is not null)
        {
            foreach (var (k, v) in extraLocal) { local[k] = v; }
        }

        var remote = Map(remoteOverride ?? RemoteFp(oldPath, "uid-1", size));
        if (extraRemote is not null)
        {
            foreach (var (k, v) in extraRemote) { remote[k] = v; }
        }

        var baseline = BaselineMap(BaselineOf(oldPath, false,
            new NodeFingerprint(oldPath, false, 100, T0, null, "hash-a"),
            RemoteFp(oldPath, "uid-1")));

        return SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);
    }

    [Fact]
    public void ALocalMove_BecomesARemoteMove_NotAnUploadPlusTrash()
    {
        var plan = ReconcileAfterLocalMove();

        var action = Assert.Single(plan.Actions);
        Assert.Equal(SyncOperation.RenameRemote, action.Operation);
        Assert.Equal("old/x.pdf", action.RelativePath);
        Assert.Equal("new/x.pdf", action.SecondaryPath);
        Assert.Equal(1, plan.Stats.FilesToMoveRemotely);
        Assert.Equal(0, plan.Stats.FilesToUpload);
        Assert.Equal(0, plan.Stats.ToTrashRemote);
        Assert.Equal(0, plan.Stats.BytesToUpload);
    }

    [Fact]
    public void ALocalRenameInPlace_IsAlsoJustARemoteMove()
    {
        var plan = ReconcileAfterLocalMove(oldPath: "notes.txt", newPath: "notes-final.txt");

        Assert.Equal(SyncOperation.RenameRemote, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void AMoveIsRefused_WhenTheContentDiffers()
    {
        // Same size, different hash: a different file that happens to be the same length. Matching on
        // size alone would move the wrong node — which is exactly why mtime/size heuristics are refused.
        var plan = ReconcileAfterLocalMove(movedHash: "hash-different");

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.UploadFile);
    }

    /// <summary>
    /// docs/PLAN-CLOUD-PROVIDERS.md P3/R2, regression from the P1-P5 adversarial review:
    /// move-detection compares the baseline's local hash against a freshly-hashed candidate's —
    /// two values that can come from different <c>IContentHasher</c>s across runs — and must
    /// apply the same algorithm-mismatch guard <c>AreEquivalent</c> already has, not a bare
    /// string comparison. Here the two hash strings coincidentally collide (a stand-in for
    /// "unrelated, since they came from different algorithms"), so trusting the string match
    /// would move the wrong node; the guard must refuse the move and fall back to the ordinary
    /// upload+trash instead.
    /// </summary>
    [Fact]
    public void AMoveIsRefused_WhenTheBaselineAndCandidateHashesCameFromDifferentAlgorithms()
    {
        const string oldPath = "old/x.pdf";
        const string newPath = "new/x.pdf";
        var local = Map(new NodeFingerprint(newPath, false, 100, T1, null, "hash-a", RemoteHashAlgorithm.QuickXor));
        var remote = Map(RemoteFp(oldPath, "uid-1", size: 100));
        var baseline = BaselineMap(BaselineOf(oldPath, false,
            new NodeFingerprint(oldPath, false, 100, T0, null, "hash-a", RemoteHashAlgorithm.Sha1),
            RemoteFp(oldPath, "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.UploadFile);
    }

    [Fact]
    public void AMoveIsRefused_WhenTheDestinationHasNoHashYet()
    {
        // The executor only hashes plausible candidates; without a hash there is nothing to match, so
        // the ordinary upload path takes it.
        var local = Map(FileFp("new/x.pdf", hash: null));
        var remote = Map(RemoteFp("old/x.pdf", "uid-1"));
        var baseline = BaselineMap(BaselineOf("old/x.pdf", false, FileFp("old/x.pdf"), RemoteFp("old/x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
    }

    [Fact]
    public void AmbiguousContent_RefusesToGuess()
    {
        // Two new local files with identical content: "which one is the move?" has no correct answer.
        var local = Map(
            new NodeFingerprint("new/x.pdf", false, 100, T1, null, "hash-a"),
            new NodeFingerprint("other/x.pdf", false, 100, T1, null, "hash-a"));
        var remote = Map(RemoteFp("old/x.pdf", "uid-1"));
        var baseline = BaselineMap(BaselineOf("old/x.pdf", false, FileFp("old/x.pdf"), RemoteFp("old/x.pdf", "uid-1")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
    }

    [Fact]
    public void AMoveIsRefused_WhenTheRemoteCopyChangedMeanwhile()
    {
        // Moving the remote node would discard the remote edit.
        var plan = ReconcileAfterLocalMove(remoteOverride: RemoteFp("old/x.pdf", "uid-1", size: 999, hash: "hash-remote-edit"));

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
    }

    [Fact]
    public void AMoveIsRefused_WhenSomethingAlreadyOccupiesTheRemoteDestination()
    {
        var plan = ReconcileAfterLocalMove(
            extraRemote: new Dictionary<string, NodeFingerprint> { ["new/x.pdf"] = RemoteFp("new/x.pdf", "uid-2", hash: "hash-other") });

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
    }

    [Fact]
    public void AFileThatMerelyAppeared_IsAnUploadNotAMove()
    {
        // Nothing disappeared, so nothing moved.
        var local = Map(new NodeFingerprint("fresh.txt", false, 10, T1, null, "hash-fresh"));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, Empty, NoBaseline, Timestamp);

        Assert.Equal(SyncOperation.UploadFile, Assert.Single(plan.Actions).Operation);
    }

    [Fact]
    public void OneDestinationCannotSatisfyTwoMoves()
    {
        // Two baseline files with identical content both vanished, and only one new file appeared. The
        // first match claims it; the second must fall back rather than plan a second move onto the
        // same destination.
        var local = Map(new NodeFingerprint("new/x.pdf", false, 100, T1, null, "hash-same"));
        var remote = Map(RemoteFp("a.pdf", "uid-1", hash: "hash-same"), RemoteFp("b.pdf", "uid-2", hash: "hash-same"));
        var baseline = BaselineMap(
            BaselineOf("a.pdf", false, new NodeFingerprint("a.pdf", false, 100, T0, null, "hash-same"), RemoteFp("a.pdf", "uid-1", hash: "hash-same")),
            BaselineOf("b.pdf", false, new NodeFingerprint("b.pdf", false, 100, T0, null, "hash-same"), RemoteFp("b.pdf", "uid-2", hash: "hash-same")));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.TwoWay, ConflictPolicy.Ask, local, remote, baseline, Timestamp);

        Assert.Equal(1, plan.Stats.FilesToMoveRemotely);
        // The other one is a genuine local deletion, so its remote copy goes to the trash.
        Assert.Equal(1, plan.Stats.ToTrashRemote);
    }

    [Fact]
    public void LocalMoveDetectionNeedsABaseline_SoOneWayMirrorsStillTransfer()
    {
        var local = Map(new NodeFingerprint("new/x.pdf", false, 100, T1, null, "hash-a"));
        var remote = Map(RemoteFp("old/x.pdf", "uid-1"));

        var plan = SyncReconciler.Reconcile(1, SyncDirection.LocalToRemote, ConflictPolicy.Ask, local, remote, NoBaseline, Timestamp);

        Assert.DoesNotContain(plan.Actions, a => a.Operation == SyncOperation.RenameRemote);
        Assert.Contains(plan.Actions, a => a.Operation == SyncOperation.UploadFile);
    }
}
