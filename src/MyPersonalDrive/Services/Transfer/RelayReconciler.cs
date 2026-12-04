using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Sync;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>
/// The decision table of a one-way drive-to-drive pair (docs/archive/PLAN-CLOUD-TRANSFER.md §4.3): source,
/// destination and baseline fingerprint maps in, a <see cref="RelayPlan"/> out. Pure, like
/// <see cref="SyncReconciler"/>, and deliberately separate from it: that table compares the source
/// against the destination directly, which across two providers would compare two different hash
/// algorithms and fall back to size and time. Here each side is compared only against its own
/// baseline snapshot. The one place source meets destination is adopting an untracked pair of
/// files, where size plus modified time is all there is (every provider keeps modified times on
/// upload, <c>ProviderCapabilities.UploadKeepsModificationTime</c>).
///
/// <list type="table">
/// <listheader><term>source · destination · baseline</term><description>decision</description></listheader>
/// <item><term>file · none · any</term><description>relay (a destination copy deleted by hand is restored: the destination is a mirror)</description></item>
/// <item><term>file · file · none</term><description>equal by size and time → adopt; otherwise conflict, foreign file</description></item>
/// <item><term>file · file · row</term><description>destination changed → conflict; else source changed → relay over it; else nothing</description></item>
/// <item><term>none · file · row</term><description>mirroring: destination unchanged → trash it, changed → conflict; not mirroring → forget the row</description></item>
/// <item><term>none · file · none</term><description>nothing: not this pair's file</description></item>
/// <item><term>none · none · row</term><description>forget the row</description></item>
/// <item><term>folder · none · any</term><description>create it</description></item>
/// <item><term>folder · folder · none</term><description>adopt</description></item>
/// <item><term>none · folder · row</term><description>mirroring: trash it unless it holds something this pair didn't put there (then conflict, and nothing under it is trashed either); not mirroring → forget the row</description></item>
/// <item><term>folder and file at one path</term><description>conflict, foreign file</description></item>
/// </list>
/// </summary>
public static class RelayReconciler
{
    private const int BandCreate = 0;
    private const int BandRelay = 1000;
    private const int BandTrash = 2000;
    private const int BandBaseline = 3000;

    public static RelayPlan Reconcile(
        IReadOnlyDictionary<string, NodeFingerprint> source,
        IReadOnlyDictionary<string, NodeFingerprint> destination,
        IReadOnlyDictionary<string, RelayBaselineEntry> baseline,
        bool mirrorDeletes = true,
        TimeSpan? mtimeTolerance = null)
    {
        var tolerance = mtimeTolerance ?? NodeFingerprintComparer.DefaultMtimeTolerance;
        var actions = new List<RelayAction>();
        var conflicts = new List<RelayConflict>();

        var trashedFolders = mirrorDeletes ? FoldersToTrash(source, destination, baseline, conflicts) : [];

        var allPaths = new SortedSet<string>(StringComparer.Ordinal);
        allPaths.UnionWith(source.Keys);
        allPaths.UnionWith(destination.Keys);
        allPaths.UnionWith(baseline.Keys);

        foreach (var path in allPaths)
        {
            source.TryGetValue(path, out var s);
            destination.TryGetValue(path, out var d);
            baseline.TryGetValue(path, out var b);

            if (trashedFolders.Contains(path))
            {
                actions.Add(Action(RelayOperation.TrashDestination, path, isFolder: true));
                continue;
            }

            if (IsUnder(path, trashedFolders))
            {
                // Trashing the folder takes everything under it along; only the rows need forgetting.
                if (b is not null)
                {
                    actions.Add(Action(RelayOperation.ClearBaseline, path, b.IsFolder));
                }

                continue;
            }

            if (s is not null && d is not null && s.IsFolder != d.IsFolder)
            {
                conflicts.Add(new RelayConflict(path, RelayConflictReason.ForeignDestinationFile));
                continue;
            }

            var isFolder = s?.IsFolder ?? d?.IsFolder ?? b?.IsFolder ?? false;
            if (isFolder)
            {
                ReconcileFolder(path, s, d, b, mirrorDeletes, actions);
            }
            else
            {
                ReconcileFile(path, s, d, b, mirrorDeletes, tolerance, actions, conflicts);
            }
        }

        actions.Sort((x, y) => x.Priority != y.Priority
            ? x.Priority.CompareTo(y.Priority)
            : StringComparer.Ordinal.Compare(x.RelativePath, y.RelativePath));
        return new RelayPlan(actions, conflicts);
    }

    private static void ReconcileFolder(string path, NodeFingerprint? s, NodeFingerprint? d, RelayBaselineEntry? b, bool mirrorDeletes, List<RelayAction> actions)
    {
        if (s is not null)
        {
            if (d is null)
            {
                actions.Add(Action(RelayOperation.CreateDestinationFolder, path, isFolder: true));
            }
            else if (b is null)
            {
                actions.Add(Action(RelayOperation.Adopt, path, isFolder: true));
            }

            return;
        }

        // Source gone. A folder that is still to be trashed was handled before this; what is left is
        // a row to forget, when not mirroring or when the destination is already gone too.
        if (b is not null && (d is null || !mirrorDeletes))
        {
            actions.Add(Action(RelayOperation.ClearBaseline, path, isFolder: true));
        }
    }

    private static void ReconcileFile(
        string path, NodeFingerprint? s, NodeFingerprint? d, RelayBaselineEntry? b, bool mirrorDeletes, TimeSpan tolerance,
        List<RelayAction> actions, List<RelayConflict> conflicts)
    {
        if (s is not null)
        {
            if (d is null)
            {
                actions.Add(Action(RelayOperation.Relay, path, isFolder: false));
            }
            else if (b is null)
            {
                if (NodeFingerprintComparer.AreEquivalent(s, d, tolerance))
                {
                    actions.Add(Action(RelayOperation.Adopt, path, isFolder: false));
                }
                else
                {
                    conflicts.Add(new RelayConflict(path, RelayConflictReason.ForeignDestinationFile));
                }
            }
            else if (NodeFingerprintComparer.IsChanged(d, b.DestinationAtRelay, tolerance))
            {
                conflicts.Add(new RelayConflict(path, RelayConflictReason.DestinationChangedOutside));
            }
            else if (NodeFingerprintComparer.IsChanged(s, b.SourceAtRelay, tolerance))
            {
                actions.Add(Action(RelayOperation.Relay, path, isFolder: false, replacesDestination: true));
            }

            return;
        }

        if (b is null)
        {
            return;
        }

        if (d is null || !mirrorDeletes)
        {
            actions.Add(Action(RelayOperation.ClearBaseline, path, isFolder: false));
        }
        else if (NodeFingerprintComparer.IsChanged(d, b.DestinationAtRelay, tolerance))
        {
            conflicts.Add(new RelayConflict(path, RelayConflictReason.DestinationChangedOutside));
        }
        else
        {
            actions.Add(Action(RelayOperation.TrashDestination, path, isFolder: false));
        }
    }

    /// <summary>
    /// The topmost destination folders a mirroring pair can trash whole: gone from the source,
    /// recorded in the baseline, and holding nothing the pair didn't put there. A folder that does
    /// hold something foreign is reported once and left; its children then go through the normal
    /// table, so this pair's own unchanged files inside it are still trashed one by one.
    /// </summary>
    private static HashSet<string> FoldersToTrash(
        IReadOnlyDictionary<string, NodeFingerprint> source,
        IReadOnlyDictionary<string, NodeFingerprint> destination,
        IReadOnlyDictionary<string, RelayBaselineEntry> baseline,
        List<RelayConflict> conflicts)
    {
        var candidates = destination
            .Where(entry => entry.Value.IsFolder && !source.ContainsKey(entry.Key) && baseline.ContainsKey(entry.Key))
            .Select(entry => entry.Key)
            .OrderBy(path => path.Length)
            .ToList();

        var trashed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in candidates)
        {
            if (IsUnder(folder, trashed))
            {
                continue;
            }

            var prefix = folder + "/";
            var holdsForeign = destination.Any(entry =>
                entry.Key.StartsWith(prefix, StringComparison.Ordinal)
                && (!baseline.TryGetValue(entry.Key, out var row)
                    || (!entry.Value.IsFolder && NodeFingerprintComparer.IsChanged(entry.Value, row.DestinationAtRelay, NodeFingerprintComparer.DefaultMtimeTolerance))));
            if (holdsForeign)
            {
                conflicts.Add(new RelayConflict(folder, RelayConflictReason.ForeignContentInDeletedFolder));
                continue;
            }

            trashed.Add(folder);
        }

        return trashed;
    }

    private static bool IsUnder(string path, HashSet<string> folders)
        => folders.Count > 0 && folders.Any(folder => path.StartsWith(folder + "/", StringComparison.Ordinal));

    private static RelayAction Action(RelayOperation operation, string path, bool isFolder, bool replacesDestination = false)
    {
        var depth = path.Count(c => c == '/');
        var priority = operation switch
        {
            RelayOperation.CreateDestinationFolder => BandCreate + depth,
            RelayOperation.Relay => BandRelay + depth,
            // Deepest first, so nothing is trashed out from under a deeper item still waiting.
            RelayOperation.TrashDestination => BandTrash + (999 - Math.Min(depth, 999)),
            _ => BandBaseline,
        };
        return new RelayAction(operation, path, isFolder, priority, replacesDestination);
    }
}
