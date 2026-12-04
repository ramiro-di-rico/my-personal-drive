using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Sync;

/// <summary>
/// Pure reconciliation engine: three fingerprint maps in, a <see cref="SyncPlan"/> out. No IO,
/// no wall-clock reads (the caller supplies <c>conflictTimestamp</c> so this stays
/// deterministic and unit-testable without a CLI or a disk). Implements the decision table in
/// docs/archive/PLAN-LOCAL-SYNC.md §5.2, updated per Appendix A's F0 findings: change detection is
/// hash-first (§5.4) and folders are never diffed by content (only by presence/absence) since
/// they carry no hash and their mtime jitters trivially whenever a child changes.
/// </summary>
public static class SyncReconciler
{
    /// <summary>Kept as the engine's public name for the tolerance; owned by <see cref="NodeFingerprintComparer"/>.</summary>
    public static readonly TimeSpan DefaultMtimeTolerance = NodeFingerprintComparer.DefaultMtimeTolerance;

    // Execution bands from §5.3, spaced widely enough that per-item depth adjustments (used to
    // order creates shallow-first and deletes deep-first) never spill into a neighboring band
    // for any realistically deep folder tree.
    private const int BandCreate = 0;
    private const int BandTransferOrRename = 1000;
    private const int BandDelete = 2000;
    private const int BandBaseline = 3000;

    public static SyncPlan Reconcile(
        int pairId,
        SyncDirection direction,
        ConflictPolicy conflictPolicy,
        IReadOnlyDictionary<string, NodeFingerprint> local,
        IReadOnlyDictionary<string, NodeFingerprint> remote,
        IReadOnlyDictionary<string, SyncBaselineEntry> baseline,
        DateTimeOffset conflictTimestamp,
        TimeSpan? mtimeTolerance = null,
        bool mirrorDeletes = true,
        bool protectForeignDestinationFiles = false)
    {
        var tolerance = mtimeTolerance ?? DefaultMtimeTolerance;
        var actions = new List<SyncAction>();
        var conflicts = new List<SyncConflict>();

        // Cross-path pre-pass, before the per-path table below: a move is the one situation the
        // decision table cannot express, because it is a statement about two paths at once. Paths it
        // claims are excluded from the main loop, which otherwise sees the source as "deleted
        // remotely" and the destination as "new remotely" and answers with a needless
        // delete-plus-download of content that never changed. §11, resolved by Appendix A #3.
        // TwoWay only. Detection correlates the CLI's `uid` against the one recorded in the
        // baseline, and one-way pairs kept no baseline when this was written. They do now
        // (SyncExecutor.KeepsBaseline), which removes the obstacle but not the work: turning it on
        // for a one-way pair is backlog B5, and until it is exercised a `RemoteToLocal` pair still
        // answers a remote move with delete+download — correct, just not free.
        var handledByMove = new HashSet<string>(StringComparer.Ordinal);
        if (direction == SyncDirection.TwoWay)
        {
            DetectRemoteMoves(local, remote, baseline, tolerance, actions, handledByMove);
            DetectLocalMoves(local, remote, baseline, tolerance, actions, handledByMove);
        }

        var allPaths = new SortedSet<string>(StringComparer.Ordinal);
        allPaths.UnionWith(local.Keys);
        allPaths.UnionWith(remote.Keys);
        allPaths.UnionWith(baseline.Keys);
        allPaths.ExceptWith(handledByMove);

        foreach (var path in allPaths)
        {
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            baseline.TryGetValue(path, out var b);
            var isFolder = l?.IsFolder ?? r?.IsFolder ?? b?.IsFolder ?? false;

            switch (direction)
            {
                case SyncDirection.RemoteToLocal:
                    ReconcileOneWay(path, isFolder, source: r, destination: l, baseline: b, tolerance,
                        createDestinationFolder: SyncOperation.CreateLocalFolder,
                        transferToDestination: SyncOperation.DownloadFile,
                        deleteDestination: SyncOperation.DeleteLocal,
                        mirrorDeletes,
                        protectForeignDestinationFiles,
                        destinationIsLocal: true,
                        conflictPolicy, conflictTimestamp,
                        actions, conflicts);
                    break;

                case SyncDirection.LocalToRemote:
                    ReconcileOneWay(path, isFolder, source: l, destination: r, baseline: b, tolerance,
                        createDestinationFolder: SyncOperation.CreateRemoteFolder,
                        transferToDestination: SyncOperation.UploadFile,
                        deleteDestination: SyncOperation.TrashRemote,
                        mirrorDeletes,
                        protectForeignDestinationFiles,
                        destinationIsLocal: false,
                        conflictPolicy, conflictTimestamp,
                        actions, conflicts);
                    break;

                default:
                    ReconcileTwoWay(path, isFolder, l, r, b, tolerance, conflictPolicy, conflictTimestamp, actions, conflicts);
                    break;
            }
        }

        var ordered = actions.OrderBy(a => a.Priority).ThenBy(a => a.RelativePath, StringComparer.Ordinal).ToList();
        return new SyncPlan(pairId, ordered, conflicts, ComputeStats(ordered, conflicts));
    }

    /// <summary>
    /// Finds files the remote side moved or renamed, and answers with a local move instead of a
    /// download. Keyed on the CLI's `uid`, which Appendix A #3 verified survives both
    /// `filesystem rename` and `filesystem move` — so this is identity, not a guess.
    ///
    /// Every condition below is a refusal to guess when the situation is anything less than
    /// unambiguous; §11.3's rule is to fall back to delete+create rather than risk a wrong move,
    /// and falling back merely costs a download.
    /// </summary>
    private static void DetectRemoteMoves(
        IReadOnlyDictionary<string, NodeFingerprint> local,
        IReadOnlyDictionary<string, NodeFingerprint> remote,
        IReadOnlyDictionary<string, SyncBaselineEntry> baseline,
        TimeSpan tolerance,
        List<SyncAction> actions,
        HashSet<string> handled)
    {
        // uid -> where it is now, remotely. Only ids seen exactly once are usable: a duplicated id
        // would make "where did it go" ambiguous, and no correct answer is worth guessing at.
        var remoteByNodeId = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, fingerprint) in remote)
        {
            if (fingerprint.IsFolder || fingerprint.NodeId is not { } nodeId)
            {
                continue;
            }

            if (!remoteByNodeId.TryAdd(nodeId, path))
            {
                ambiguousIds.Add(nodeId);
            }
        }

        foreach (var (oldPath, entry) in baseline)
        {
            if (entry.IsFolder || entry.RemoteAtSync?.NodeId is not { } nodeId)
            {
                continue; // folders aren't moved as units here — their children are each detected
            }

            if (ambiguousIds.Contains(nodeId) || remote.ContainsKey(oldPath))
            {
                continue; // still where it was, or we can't tell which node is which
            }

            if (!remoteByNodeId.TryGetValue(nodeId, out var newPath) || newPath == oldPath)
            {
                continue; // genuinely gone, not moved — the table's delete row handles it
            }

            // The move must be *only* a move. If the content changed too, let the ordinary
            // download path deal with it; a move plus an edit is not worth a special case.
            if (!AreEquivalent(remote[newPath], entry.RemoteAtSync, tolerance))
            {
                continue;
            }

            // The local side has to still hold the old path, untouched, and have nothing in the way
            // at the new one. Otherwise moving the local file would destroy a local change or
            // overwrite an unrelated file.
            if (!local.TryGetValue(oldPath, out var localOld)
                || !AreEquivalent(localOld, entry.LocalAtSync, tolerance)
                || local.ContainsKey(newPath))
            {
                continue;
            }

            actions.Add(new SyncAction(SyncOperation.RenameLocal, oldPath, newPath, localOld.Size,
                PriorityFor(SyncOperation.RenameLocal, oldPath)));
            handled.Add(oldPath);
            handled.Add(newPath);
        }
    }

    /// <summary>
    /// Finds files the *local* side moved or renamed, and answers with a remote move instead of an
    /// upload plus a trash — §11's other half.
    ///
    /// Unlike the remote side there is no stable local id to key on: §11.2's <c>st_ino</c> isn't
    /// reachable from .NET without a platform P/Invoke. So this uses §11.3's content match, and
    /// insists on the strong form of it: **size and SHA-1 must both equal what the baseline recorded**,
    /// with exactly one candidate. Never mtime — a rename doesn't change mtime, but neither does
    /// anything else about an unrelated file that happens to be the same size, and mtime alone would
    /// make this a guess rather than a match.
    ///
    /// Requires the caller to have filled <see cref="NodeFingerprint.ContentHash"/> on newly-appeared
    /// local files (<see cref="SyncExecutor"/> does, only for plausible candidates), since
    /// <see cref="LocalScanner"/> is stat-only and this function does no IO.
    /// </summary>
    private static void DetectLocalMoves(
        IReadOnlyDictionary<string, NodeFingerprint> local,
        IReadOnlyDictionary<string, NodeFingerprint> remote,
        IReadOnlyDictionary<string, SyncBaselineEntry> baseline,
        TimeSpan tolerance,
        List<SyncAction> actions,
        HashSet<string> handled)
    {
        // Newly-appeared local files that carry a hash: the only possible destinations of a move.
        var candidates = local
            .Where(entry => !entry.Value.IsFolder
                            && entry.Value.ContentHash is not null
                            && !baseline.ContainsKey(entry.Key)
                            && !handled.Contains(entry.Key))
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        foreach (var (oldPath, entry) in baseline)
        {
            if (entry.IsFolder || handled.Contains(oldPath) || local.ContainsKey(oldPath))
            {
                continue; // folders aren't moved as units; and it hasn't disappeared locally
            }

            if (entry.LocalAtSync?.ContentHash is not { } hash || entry.LocalAtSync.Size is not { } size)
            {
                continue; // nothing recorded to match against
            }

            // `entry.LocalAtSync` is a *persisted* baseline fingerprint — possibly written by an
            // earlier run under a different `IContentHasher` than whatever hashed today's
            // `candidates` (docs/PLAN-CLOUD-PROVIDERS.md P3/P6) — so this needs the same
            // algorithm-mismatch guard as `AreEquivalent`, not a bare string comparison.
            var matches = candidates
                .Where(c => c.Value.Size == size
                            && !NodeFingerprintComparer.IsAlgorithmMismatch(c.Value.HashAlgorithm, entry.LocalAtSync.HashAlgorithm)
                            && string.Equals(c.Value.ContentHash, hash, StringComparison.Ordinal))
                .ToList();

            if (matches.Count != 1)
            {
                continue; // none, or ambiguous — §11.3 says fall back rather than pick one
            }

            var newPath = matches[0].Key;

            // The remote side must still hold the old path untouched, and have nothing at the new one:
            // otherwise moving the remote node would discard a remote change or overwrite a different
            // file.
            if (!remote.TryGetValue(oldPath, out var remoteOld)
                || !AreEquivalent(remoteOld, entry.RemoteAtSync, tolerance)
                || remote.ContainsKey(newPath))
            {
                continue;
            }

            actions.Add(new SyncAction(SyncOperation.RenameRemote, oldPath, newPath, matches[0].Value.Size,
                PriorityFor(SyncOperation.RenameRemote, oldPath)));
            handled.Add(oldPath);
            handled.Add(newPath);
            candidates.Remove(matches[0]); // one destination can only be one move's target
        }
    }

    /// <summary>
    /// RemoteToLocal / LocalToRemote: the source side is always authoritative. The baseline is
    /// consulted for one question only (see <paramref name="protectForeignDestinationFiles"/>);
    /// otherwise diverging destination-side changes are simply overwritten (per §5.2's note on
    /// one-way modes), which is exactly why F1 starts with RemoteToLocal: it's the direction that
    /// can't destroy cloud data.
    ///
    /// <paramref name="mirrorDeletes"/> is the opt-out from the "mirror" half of that: when
    /// false, a destination-only item is left alone instead of deleted, turning the pair into an
    /// additive one-way copy (docs/archive/INTERFACE_IMPROVEMENT_PLAN.md — "keep what's already there").
    /// Creates and transfers are unaffected either way; the source side is still authoritative
    /// for anything it actually has an opinion about.
    ///
    /// <paramref name="protectForeignDestinationFiles"/> is the opt-out from the *authoritative*
    /// half, and the one thing that makes two providers able to mirror into one local folder
    /// (docs/archive/PLAN-LOCAL-SYNC.md §12). When set — only for a pair with
    /// <see cref="SyncPair.SharesLocalFolder"/> — a destination file this pair has no baseline row
    /// for is not overwritten; it raises <see cref="ConflictReason.ForeignDestinationFile"/>
    /// instead. Without it, two pairs sharing a folder overwrite each other's copy of any
    /// same-named file on every single run, each one seeing the other's file as a stale
    /// destination.
    ///
    /// This is the one place a one-way pair consults the baseline. It answers exactly one question
    /// — "did I write this?" — and nothing else about it is read: the source side stays
    /// authoritative for everything this pair does own. A one-way pair keeps a baseline whether or
    /// not this is set (SyncExecutor.KeepsBaseline), so turning the flag off changes what is read,
    /// never what is recorded.
    /// </summary>
    private static void ReconcileOneWay(
        string path, bool isFolder, NodeFingerprint? source, NodeFingerprint? destination,
        SyncBaselineEntry? baseline, TimeSpan tolerance,
        SyncOperation createDestinationFolder, SyncOperation transferToDestination, SyncOperation deleteDestination,
        bool mirrorDeletes,
        bool protectForeignDestinationFiles,
        bool destinationIsLocal,
        ConflictPolicy conflictPolicy, DateTimeOffset conflictTimestamp,
        List<SyncAction> actions, List<SyncConflict> conflicts)
    {
        if (source is null)
        {
            if (destination is null)
            {
                // Gone from both sides with a baseline row still naming it: forget the row, exactly
                // as the two-way table's last line does. One-way pairs only started keeping a
                // baseline when the status badges needed one, and without this the rows for deleted
                // paths would accumulate for the life of the pair — and keep `SyncStatusIndex`
                // answering about paths that no longer exist anywhere.
                if (baseline is not null)
                {
                    actions.Add(new SyncAction(SyncOperation.ClearBaseline, path, null, null, PriorityFor(SyncOperation.ClearBaseline, path)));
                }

                return;
            }

            if (mirrorDeletes)
            {
                actions.Add(new SyncAction(deleteDestination, path, null, null, PriorityFor(deleteDestination, path)));
            }

            return;
        }

        if (isFolder)
        {
            if (destination is null)
            {
                actions.Add(new SyncAction(createDestinationFolder, path, null, null, PriorityFor(createDestinationFolder, path)));
            }
            else if (baseline is null && !protectForeignDestinationFiles)
            {
                // Backfill, same as the equal-files case below. Folders are compared by presence,
                // so one that exists on both sides is settled by definition.
                actions.Add(UpdateBaselineOnly(path));
            }

            return;
        }

        if (destination is null)
        {
            actions.Add(new SyncAction(transferToDestination, path, null, source.Size, PriorityFor(transferToDestination, path)));
            return;
        }

        if (!IsChanged(source, destination, tolerance))
        {
            // Already equal, and no row saying so. The two-way table's `✓ ✓ ✗` row answers this with
            // `UpdateBaselineOnly` and one-way now needs the same answer, for two reasons that
            // arrive together: a pair that predates SyncExecutor.KeepsBaseline has a whole tree in
            // this state and would otherwise never write a single row — it has nothing left to
            // transfer, so nothing would ever call RecordAsync — and until it does, every one of
            // those rows draws the `NotSynced` badge. It costs one pass of baseline-only items, once.
            //
            // Not for a protected pair, though: there "no baseline row" means "someone else put
            // this here", and recording a row would quietly transfer ownership of a foreign file to
            // this pair on the grounds that it currently happens to be identical. Identical is the
            // one case where the protection costs nothing to keep.
            if (baseline is null && !protectForeignDestinationFiles)
            {
                actions.Add(UpdateBaselineOnly(path));
            }

            return;
        }

        // The destination differs. Normally the source wins outright; on a shared folder, a file
        // with no baseline row was put there by something other than this pair, and "differs from
        // my source" is not evidence it is stale.
        if (protectForeignDestinationFiles && baseline is null)
        {
            ResolveOneWayConflict(
                path, source, destination, destinationIsLocal, transferToDestination,
                conflictPolicy, conflictTimestamp, actions, conflicts);
            return;
        }

        actions.Add(new SyncAction(transferToDestination, path, null, source.Size, PriorityFor(transferToDestination, path)));
    }

    /// <summary>
    /// Resolves a <see cref="ConflictReason.ForeignDestinationFile"/> without ever writing to the
    /// pair's source side — which is what separates this from <see cref="ResolveConflict"/>, whose
    /// <see cref="ConflictPolicy.PreferLocal"/> branch uploads. A one-way pair that touched its
    /// source would stop being one-way, and for <see cref="SyncDirection.RemoteToLocal"/> that
    /// means writing to the cloud, which is the one thing that direction exists to rule out.
    ///
    /// So the policy is read as a statement about sides, not about source and destination:
    /// "prefer local" keeps the local file whether local is this pair's source or its destination.
    /// </summary>
    private static void ResolveOneWayConflict(
        string path, NodeFingerprint source, NodeFingerprint destination, bool destinationIsLocal,
        SyncOperation transferToDestination,
        ConflictPolicy policy, DateTimeOffset conflictTimestamp,
        List<SyncAction> actions, List<SyncConflict> conflicts)
    {
        conflicts.Add(new SyncConflict(path, ConflictReason.ForeignDestinationFile));

        var sourceWins = policy switch
        {
            // Destination local means the source is the remote, and vice versa.
            ConflictPolicy.PreferLocal => !destinationIsLocal,
            ConflictPolicy.PreferRemote => destinationIsLocal,
            _ => false,
        };

        if (sourceWins)
        {
            actions.Add(new SyncAction(transferToDestination, path, null, source.Size, PriorityFor(transferToDestination, path)));
            return;
        }

        if (policy == ConflictPolicy.KeepBoth)
        {
            // The foreign file is moved aside under a conflict name and the source's copy takes the
            // original path, so both survive and neither pair loses its own view of it. Renaming
            // the *destination* rather than landing the source under the conflict name keeps the
            // path the source owns pointing at the source's content, which is what the pair's next
            // run expects to find.
            var conflictCopyPath = BuildConflictCopyPath(path, conflictTimestamp);
            actions.Add(new SyncAction(SyncOperation.ResolveConflictKeepBoth, path, conflictCopyPath, destination.Size, PriorityFor(SyncOperation.ResolveConflictKeepBoth, path)));
            actions.Add(new SyncAction(transferToDestination, path, null, source.Size, PriorityFor(transferToDestination, path)));
            return;
        }

        // Ask, or a policy that resolves in the destination's favour: leave the file alone. The
        // conflict is recorded above for the UI, and the pair simply does not own this path.
    }

    private static void ReconcileTwoWay(
        string path, bool isFolder, NodeFingerprint? l, NodeFingerprint? r, SyncBaselineEntry? b,
        TimeSpan tolerance, ConflictPolicy policy, DateTimeOffset conflictTimestamp,
        List<SyncAction> actions, List<SyncConflict> conflicts)
    {
        var inL = l is not null;
        var inR = r is not null;
        var inB = b is not null;

        if (inL && inR && !inB)
        {
            if (!isFolder && IsChanged(l, r, tolerance))
            {
                ResolveConflict(path, isFolder, l, r, policy, ConflictReason.BothAppearedDiffering, conflictTimestamp, actions, conflicts);
            }
            else
            {
                actions.Add(UpdateBaselineOnly(path));
            }

            return;
        }

        if (inL && !inR && !inB)
        {
            var op = isFolder ? SyncOperation.CreateRemoteFolder : SyncOperation.UploadFile;
            actions.Add(new SyncAction(op, path, null, l!.Size, PriorityFor(op, path)));
            return;
        }

        if (!inL && inR && !inB)
        {
            var op = isFolder ? SyncOperation.CreateLocalFolder : SyncOperation.DownloadFile;
            actions.Add(new SyncAction(op, path, null, r!.Size, PriorityFor(op, path)));
            return;
        }

        if (inL && inR && inB)
        {
            var lChanged = !isFolder && IsChanged(l, b!.LocalAtSync, tolerance);
            var rChanged = !isFolder && IsChanged(r, b!.RemoteAtSync, tolerance);

            if (!lChanged && !rChanged)
            {
                return;
            }

            if (lChanged && !rChanged)
            {
                actions.Add(new SyncAction(SyncOperation.UploadFile, path, null, l!.Size, PriorityFor(SyncOperation.UploadFile, path)));
                return;
            }

            if (!lChanged)
            {
                actions.Add(new SyncAction(SyncOperation.DownloadFile, path, null, r!.Size, PriorityFor(SyncOperation.DownloadFile, path)));
                return;
            }

            ResolveConflict(path, isFolder, l, r, policy, ConflictReason.BothChanged, conflictTimestamp, actions, conflicts);
            return;
        }

        if (inL && !inR && inB)
        {
            var lChanged = !isFolder && IsChanged(l, b!.LocalAtSync, tolerance);
            if (!lChanged)
            {
                actions.Add(new SyncAction(SyncOperation.DeleteLocal, path, null, null, PriorityFor(SyncOperation.DeleteLocal, path)));
            }
            else
            {
                // Auto-resolved, not policy-gated: recreating it remotely can't lose data (the
                // local copy is untouched either way). See docs/archive/PLAN-LOCAL-SYNC.md §5.2.
                conflicts.Add(new SyncConflict(path, ConflictReason.RemoteDeletedLocalChanged));
                var op = isFolder ? SyncOperation.CreateRemoteFolder : SyncOperation.UploadFile;
                actions.Add(new SyncAction(op, path, null, l!.Size, PriorityFor(op, path)));
            }

            return;
        }

        if (!inL && inR && inB)
        {
            var rChanged = !isFolder && IsChanged(r, b!.RemoteAtSync, tolerance);
            if (!rChanged)
            {
                actions.Add(new SyncAction(SyncOperation.TrashRemote, path, null, null, PriorityFor(SyncOperation.TrashRemote, path)));
            }
            else
            {
                conflicts.Add(new SyncConflict(path, ConflictReason.LocalDeletedRemoteChanged));
                var op = isFolder ? SyncOperation.CreateLocalFolder : SyncOperation.DownloadFile;
                actions.Add(new SyncAction(op, path, null, r!.Size, PriorityFor(op, path)));
            }

            return;
        }

        if (!inL && !inR && inB)
        {
            actions.Add(new SyncAction(SyncOperation.ClearBaseline, path, null, null, PriorityFor(SyncOperation.ClearBaseline, path)));
        }
    }

    /// <summary>
    /// A real content conflict (both sides changed, or both appeared differing with no
    /// baseline to break the tie). Policy-gated, unlike the auto-resolved
    /// delete-vs-modify branches above.
    /// </summary>
    private static void ResolveConflict(
        string path, bool isFolder, NodeFingerprint? l, NodeFingerprint? r,
        ConflictPolicy policy, ConflictReason reason, DateTimeOffset conflictTimestamp,
        List<SyncAction> actions, List<SyncConflict> conflicts)
    {
        conflicts.Add(new SyncConflict(path, reason));

        switch (policy)
        {
            case ConflictPolicy.PreferLocal:
                var uploadOp = isFolder ? SyncOperation.CreateRemoteFolder : SyncOperation.UploadFile;
                actions.Add(new SyncAction(uploadOp, path, null, l?.Size, PriorityFor(uploadOp, path)));
                break;

            case ConflictPolicy.PreferRemote:
                var downloadOp = isFolder ? SyncOperation.CreateLocalFolder : SyncOperation.DownloadFile;
                actions.Add(new SyncAction(downloadOp, path, null, r?.Size, PriorityFor(downloadOp, path)));
                break;

            case ConflictPolicy.KeepBoth:
                var conflictCopyPath = BuildConflictCopyPath(path, conflictTimestamp);
                actions.Add(new SyncAction(SyncOperation.ResolveConflictKeepBoth, path, conflictCopyPath, l?.Size, PriorityFor(SyncOperation.ResolveConflictKeepBoth, path)));
                break;

            case ConflictPolicy.Ask:
            default:
                // No action yet: the conflict is recorded above; the UI resolves it later and
                // the executor marks the corresponding SyncQueue row 'Conflict' in the meantime.
                break;
        }
    }

    private static string BuildConflictCopyPath(string relativePath, DateTimeOffset timestamp)
    {
        var lastSlash = relativePath.LastIndexOf('/');
        var directory = lastSlash < 0 ? string.Empty : relativePath[..lastSlash];
        var fileName = lastSlash < 0 ? relativePath : relativePath[(lastSlash + 1)..];

        var dot = fileName.LastIndexOf('.');
        var baseName = dot > 0 ? fileName[..dot] : fileName;
        var extension = dot > 0 ? fileName[dot..] : string.Empty;

        var stamped = $"{baseName} (local conflict {timestamp:yyyy-MM-dd HH-mm-ss}){extension}";
        return directory.Length == 0 ? stamped : $"{directory}/{stamped}";
    }

    private static SyncAction UpdateBaselineOnly(string path)
        => new(SyncOperation.UpdateBaselineOnly, path, null, null, PriorityFor(SyncOperation.UpdateBaselineOnly, path));

    /// <summary>
    /// Delegates to <see cref="NodeFingerprintComparer"/>, which owns §5.4's comparison — the
    /// badge layer (docs/archive/PLAN-SYNC-VISIBILITY.md) needs the identical predicate, and two copies
    /// of it would let a row's badge disagree with the plan the engine produced. Kept as private
    /// wrappers so the call sites below read the same as they did before the extraction.
    /// </summary>
    private static bool IsChanged(NodeFingerprint? current, NodeFingerprint? baseline, TimeSpan tolerance)
        => NodeFingerprintComparer.IsChanged(current, baseline, tolerance);

    private static bool AreEquivalent(NodeFingerprint? a, NodeFingerprint? b, TimeSpan tolerance)
        => NodeFingerprintComparer.AreEquivalent(a, b, tolerance);

    private static int PriorityFor(SyncOperation operation, string relativePath)
    {
        var depth = relativePath.Count(c => c == '/');
        return operation switch
        {
            SyncOperation.CreateLocalFolder or SyncOperation.CreateRemoteFolder => BandCreate + depth,
            SyncOperation.DownloadFile or SyncOperation.UploadFile
                or SyncOperation.ResolveConflictKeepBoth
                or SyncOperation.RenameLocal or SyncOperation.RenameRemote => BandTransferOrRename,
            SyncOperation.DeleteLocal or SyncOperation.TrashRemote => Math.Max(BandTransferOrRename + 1, BandDelete - depth),
            _ => BandBaseline,
        };
    }

    private static SyncPlanStats ComputeStats(IReadOnlyList<SyncAction> actions, IReadOnlyList<SyncConflict> conflicts)
    {
        int filesToDownload = 0, filesToUpload = 0, foldersLocal = 0, foldersRemote = 0, deleteLocal = 0, trashRemote = 0, movesLocal = 0, movesRemote = 0;
        long bytesToDownload = 0, bytesToUpload = 0;

        foreach (var action in actions)
        {
            switch (action.Operation)
            {
                case SyncOperation.DownloadFile:
                    filesToDownload++;
                    bytesToDownload += action.Bytes ?? 0;
                    break;
                case SyncOperation.UploadFile:
                    filesToUpload++;
                    bytesToUpload += action.Bytes ?? 0;
                    break;
                case SyncOperation.CreateLocalFolder:
                    foldersLocal++;
                    break;
                case SyncOperation.CreateRemoteFolder:
                    foldersRemote++;
                    break;
                case SyncOperation.DeleteLocal:
                    deleteLocal++;
                    break;
                case SyncOperation.TrashRemote:
                    trashRemote++;
                    break;
                case SyncOperation.RenameLocal:
                    movesLocal++;
                    break;
                case SyncOperation.RenameRemote:
                    movesRemote++;
                    break;
                case SyncOperation.ResolveConflictKeepBoth:
                    filesToDownload++;
                    filesToUpload++;
                    bytesToDownload += action.Bytes ?? 0;
                    bytesToUpload += action.Bytes ?? 0;
                    break;
            }
        }

        return new SyncPlanStats(filesToDownload, filesToUpload, foldersLocal, foldersRemote, deleteLocal, trashRemote, conflicts.Count, bytesToDownload, bytesToUpload, movesLocal, movesRemote);
    }
}
