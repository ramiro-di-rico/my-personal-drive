using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Sync;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>What one run of a drive-to-drive pair did (docs/archive/PLAN-CLOUD-TRANSFER.md T3b).</summary>
/// <param name="NotCopied">Files the relay skipped or failed, with the reason.</param>
/// <param name="Failures">Folders that couldn't be created and items that couldn't be trashed, by relative path.</param>
/// <param name="Error">Why the whole run failed (signed out, folder gone, …); null otherwise.</param>
public sealed record RelayRunResult(
    SyncPairStatus Status,
    int Relayed,
    int Adopted,
    int Trashed,
    IReadOnlyList<RelayConflict> Conflicts,
    IReadOnlyList<RelayFileResult> NotCopied,
    IReadOnlyList<(string RelativePath, string Error)> Failures,
    string? Error = null);

/// <summary>
/// Runs a drive-to-drive pair once (docs/archive/PLAN-CLOUD-TRANSFER.md T3b): scans both sides with
/// <see cref="RemoteScanner"/>, decides with <see cref="RelayReconciler"/>, then creates folders,
/// relays files folder by folder through <see cref="CloudFileRelay"/>, trashes what the source no
/// longer has, and records each settled path in the baseline. A path that fails is left out of the
/// baseline, so the next run decides it again.
/// </summary>
public sealed class RelayPairRunner
{
    private readonly RelayStateStore _store;
    private readonly CloudFileRelay _relay;
    private readonly TimeProvider _time;

    public RelayPairRunner(RelayStateStore store, CloudFileRelay relay, TimeProvider? time = null)
    {
        _store = store;
        _relay = relay;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Runs the pair and stores the outcome on it. Never throws for a failed run, which comes back
    /// as <see cref="SyncPairStatus.Error"/>; cancellation is the one exception that escapes.
    /// </summary>
    public async Task<RelayRunResult> RunAsync(RelayPair pair, ICloudDriveProvider source, ICloudDriveProvider destination, CancellationToken cancellationToken = default)
    {
        RelayRunResult result;
        try
        {
            result = await RunCoreAsync(pair, source, destination, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (ex is InvalidOperationException or IOException or UnauthorizedAccessException))
        {
            result = new RelayRunResult(SyncPairStatus.Error, 0, 0, 0, [], [], [], ex.DescribeForUser().Render());
        }

        await _store.UpdateRunResultAsync(pair.Id, _time.GetUtcNow(), result.Status, result.Error ?? Summary(result), cancellationToken);
        return result;
    }

    private async Task<RelayRunResult> RunCoreAsync(RelayPair pair, ICloudDriveProvider source, ICloudDriveProvider destination, CancellationToken cancellationToken)
    {
        var sourceMapper = new PathMapper(pair.SourcePath, "/");
        var destinationMapper = new PathMapper(pair.DestinationPath, "/");
        var sourceNodes = await new RemoteScanner(source).ScanAsync(pair.SourcePath, sourceMapper, new ExclusionMatcher(), cancellationToken: cancellationToken);
        var destinationNodes = await new RemoteScanner(destination).ScanAsync(pair.DestinationPath, destinationMapper, new ExclusionMatcher(), cancellationToken: cancellationToken);
        var baseline = await _store.LoadBaselineAsync(pair.Id, cancellationToken);
        var plan = RelayReconciler.Reconcile(sourceNodes, destinationNodes, baseline, pair.MirrorDeletes);

        var record = new List<RelayBaselineEntry>();
        var clear = new List<string>();
        var notCopied = new List<RelayFileResult>();
        var failures = new List<(string, string)>();
        var conflicts = new List<RelayConflict>(plan.Conflicts);
        var failedFolders = new HashSet<string>(StringComparer.Ordinal);
        int relayed = 0, adopted = 0, trashed = 0;

        foreach (var action in plan.Actions.Where(a => a.Operation == RelayOperation.CreateDestinationFolder))
        {
            if (IsUnderAny(action.RelativePath, failedFolders))
            {
                failedFolders.Add(action.RelativePath);
                continue;
            }

            try
            {
                await destination.Operations.CreateFolderAsync(destinationMapper.ToRemoteAbsolute(ParentOf(action.RelativePath)), NameOf(action.RelativePath), cancellationToken);
            }
            catch (DriveException ex) when (ex.Kind == DriveErrorKind.AlreadyExists)
            {
                // Made between the scan and now; it is there, which is all this step wants.
            }
            catch (DriveException ex) when (DriveBatch.IsPerFileFailure(ex.Kind))
            {
                failedFolders.Add(action.RelativePath);
                failures.Add((action.RelativePath, ex.Message));
                continue;
            }

            record.Add(new RelayBaselineEntry(action.RelativePath, true, sourceNodes[action.RelativePath], null));
        }

        // One relay per destination folder, because that is how CloudFileRelay batches and confirms;
        // all of them through one job, so they run side by side. New files go with Skip and changed
        // ones with Replace: a file that appeared at the destination after the scan is reported as
        // already there rather than overwritten.
        var relays = plan.Actions
            .Where(a => a.Operation == RelayOperation.Relay && !IsUnderAny(a.RelativePath, failedFolders))
            .GroupBy(a => (Parent: ParentOf(a.RelativePath), a.ReplacesDestination))
            .ToList();
        IReadOnlyList<RelayFileResult>[] relayResults;
        using (var job = _relay.StartJob(source, destination, cancellationToken))
        {
            relayResults = await Task.WhenAll(relays.Select(group => job.RelayAsync(
                group.Select(a => ToDriveItem(sourceNodes[a.RelativePath], sourceMapper)).ToList(),
                destinationMapper.ToRemoteAbsolute(group.Key.Parent),
                group.Key.ReplacesDestination ? UploadConflictStrategy.Replace : UploadConflictStrategy.Skip)));
        }

        foreach (var (group, results) in relays.Zip(relayResults))
        {
            foreach (var (action, outcome) in group.Zip(results))
            {
                if (outcome.Outcome == RelayOutcome.Relayed)
                {
                    relayed++;
                    var sourceNode = sourceNodes[action.RelativePath];
                    // What the destination will report for it next scan: the source's size and
                    // modified time (kept on upload) and the hash of the bytes uploaded, in the
                    // destination's own algorithm. Comparing this to the next scan is what tells a
                    // copy someone changed from one left alone.
                    var destinationNode = new NodeFingerprint(
                        action.RelativePath, false, sourceNode.Size, sourceNode.ModifiedAt, null,
                        outcome.DestinationHash, outcome.DestinationHash is null ? null : outcome.DestinationHashAlgorithm);
                    record.Add(new RelayBaselineEntry(action.RelativePath, false, sourceNode, destinationNode));
                }
                else if (outcome.SkipReason == RelaySkipReason.AlreadyExists)
                {
                    conflicts.Add(new RelayConflict(action.RelativePath, RelayConflictReason.ForeignDestinationFile));
                }
                else
                {
                    notCopied.Add(outcome);
                }
            }
        }

        foreach (var action in plan.Actions.Where(a => a.Operation == RelayOperation.TrashDestination))
        {
            try
            {
                await destination.Operations.TrashItemAsync(destinationMapper.ToRemoteAbsolute(action.RelativePath), cancellationToken);
                trashed++;
                clear.Add(action.RelativePath);
            }
            catch (DriveException ex) when (ex.Kind == DriveErrorKind.NotFound)
            {
                clear.Add(action.RelativePath);
            }
            catch (DriveException ex) when (DriveBatch.IsPerFileFailure(ex.Kind))
            {
                failures.Add((action.RelativePath, ex.Message));
            }
        }

        foreach (var action in plan.Actions.Where(a => a.Operation == RelayOperation.Adopt))
        {
            adopted++;
            record.Add(new RelayBaselineEntry(action.RelativePath, action.IsFolder, sourceNodes[action.RelativePath], destinationNodes[action.RelativePath]));
        }

        clear.AddRange(plan.Actions.Where(a => a.Operation == RelayOperation.ClearBaseline).Select(a => a.RelativePath));

        await _store.RecordAsync(pair.Id, record, cancellationToken);
        await _store.ClearBaselineAsync(pair.Id, clear, cancellationToken);

        var status = conflicts.Count == 0 && notCopied.Count == 0 && failures.Count == 0 ? SyncPairStatus.Ok : SyncPairStatus.PartialFailure;
        return new RelayRunResult(status, relayed, adopted, trashed, conflicts, notCopied, failures);
    }

    /// <summary>A short English line for the pair's LastError column, the console and the crash log; the UI words its own from the counts.</summary>
    private static string? Summary(RelayRunResult result)
        => result.Status == SyncPairStatus.Ok
            ? null
            : $"{result.Conflicts.Count} conflict(s), {result.NotCopied.Count} not copied, {result.Failures.Count} failed.";

    private static DriveItem ToDriveItem(NodeFingerprint node, PathMapper mapper)
        => new(mapper.ToRemoteAbsolute(node.RelativePath), NameOf(node.RelativePath), IsFolder: false,
            Size: node.Size, ModifiedAt: node.ModifiedAt, NodeId: node.NodeId, ContentHash: node.ContentHash);

    private static string ParentOf(string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        return slash < 0 ? string.Empty : relativePath[..slash];
    }

    private static string NameOf(string relativePath) => relativePath[(relativePath.LastIndexOf('/') + 1)..];

    private static bool IsUnderAny(string path, HashSet<string> folders)
        => folders.Count > 0 && folders.Any(folder => path.StartsWith(folder + "/", StringComparison.Ordinal));
}
