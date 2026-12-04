using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>Batch limits for <see cref="CloudFileRelay"/>. See docs/archive/PLAN-CLOUD-TRANSFER.md §2.3/§2.4.</summary>
/// <param name="MaxFilesPerBatch">How many files share one download and one upload call.</param>
/// <param name="MaxBytesPerBatch">How many bytes one batch may stage; a single larger file still gets a batch of its own.</param>
/// <param name="MaxConcurrency">
/// Batches in flight at once, and calls each provider is given at once. Null means each provider's
/// own <see cref="ProviderCapabilities.MaxRecommendedConcurrency"/>, and the lower of the two for batches.
/// </param>
public sealed record RelayOptions(int MaxFilesPerBatch = 32, long MaxBytesPerBatch = 256L * 1024 * 1024, int? MaxConcurrency = null);

/// <summary>
/// Copies files from one provider to another through a local staging folder that it empties as it
/// goes, so the machine running it keeps nothing (docs/archive/PLAN-CLOUD-TRANSFER.md T1). For each file:
/// skip what can't be copied, download, check the download against the source's hash, stamp the
/// source's modified time on the staged copy, hash it in the destination's algorithm, upload, and
/// confirm the destination now lists it. Files are grouped into batches so Proton pays one CLI
/// start per batch rather than per file.
/// </summary>
public sealed class CloudFileRelay
{
    private readonly RelayStaging _staging;
    private readonly RelayOptions _options;

    public CloudFileRelay(RelayStaging staging, RelayOptions? options = null)
    {
        _staging = staging;
        _options = options ?? new RelayOptions();
    }

    /// <summary>
    /// Starts a job between two providers. Folders relayed through one job run side by side under
    /// its shared limits, so a tree of small folders isn't copied one folder at a time.
    /// </summary>
    public RelayJob StartJob(ICloudDriveProvider source, ICloudDriveProvider destination, CancellationToken cancellationToken = default)
        => new(_staging, _options, source, destination, cancellationToken);

    /// <summary>A job of one folder; see <see cref="RelayJob.RelayAsync"/>.</summary>
    public async Task<IReadOnlyList<RelayFileResult>> RelayAsync(
        ICloudDriveProvider source,
        IReadOnlyList<DriveItem> files,
        ICloudDriveProvider destination,
        string destinationParentPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.Skip,
        CancellationToken cancellationToken = default)
    {
        using var job = StartJob(source, destination, cancellationToken);
        return await job.RelayAsync(files, destinationParentPath, strategy);
    }
}

/// <summary>
/// One run of <see cref="CloudFileRelay"/> from a source to a destination (docs/archive/PLAN-CLOUD-TRANSFER.md
/// §2.3). Its <see cref="RelayAsync"/> calls may overlap, one per destination folder, and share the
/// job's limits: how many batches are staged at once, which bounds disk use, and how many calls
/// each provider is given at once. A failure that would hit every file cancels the whole job, so
/// the other folders stop instead of repeating it.
/// </summary>
public sealed class RelayJob : IDisposable
{
    private readonly RelayStaging _staging;
    private readonly RelayOptions _options;
    private readonly ICloudDriveProvider _source;
    private readonly ICloudDriveProvider _destination;
    private readonly CancellationTokenSource _cancel;
    private readonly int _batchConcurrency;
    private readonly SemaphoreSlim _batches;
    private readonly SemaphoreSlim _sourceCalls;
    private readonly SemaphoreSlim _destinationCalls;

    internal RelayJob(RelayStaging staging, RelayOptions options, ICloudDriveProvider source, ICloudDriveProvider destination, CancellationToken cancellationToken)
    {
        _staging = staging;
        _options = options;
        _source = source;
        _destination = destination;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _batchConcurrency = Math.Max(1, options.MaxConcurrency
            ?? Math.Min(source.Capabilities.MaxRecommendedConcurrency, destination.Capabilities.MaxRecommendedConcurrency));
        _batches = new SemaphoreSlim(_batchConcurrency);
        _sourceCalls = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency ?? source.Capabilities.MaxRecommendedConcurrency));
        _destinationCalls = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency ?? destination.Capabilities.MaxRecommendedConcurrency));
    }

    /// <summary>Cancelled when the caller cancels or any folder of the job hits a failure that stops it.</summary>
    public CancellationToken CancellationToken => _cancel.Token;

    /// <summary>Stops every folder still in flight, as a failure in one of them does.</summary>
    public void Cancel() => _cancel.Cancel();

    public void Dispose()
    {
        _cancel.Dispose();
        _batches.Dispose();
        _sourceCalls.Dispose();
        _destinationCalls.Dispose();
    }

    /// <summary>
    /// Relays <paramref name="files"/> into <paramref name="destinationParentPath"/>. Returns one
    /// result per file, in the same order. A failure that would hit every file (signed out,
    /// offline, out of quota) is thrown instead, as is not having the disk space to stage.
    /// </summary>
    /// <param name="files">Files only, as listed by the source. Folders are the caller's to create.</param>
    /// <param name="strategy">What to do when the destination already has the name. Skip (the default) makes a re-run a cheap resume.</param>
    public async Task<IReadOnlyList<RelayFileResult>> RelayAsync(
        IReadOnlyList<DriveItem> files,
        string destinationParentPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.Skip)
    {
        if (files.Any(file => file.IsFolder))
        {
            throw new ArgumentException("Only files can be relayed; create folders at the destination first.", nameof(files));
        }

        try
        {
            var results = new RelayFileResult?[files.Count];
            var toRelay = SkipWhatCannotBeRelayed(_source, files, _destination, results);
            if (toRelay.Count == 0)
            {
                return results!;
            }

            var batches = MakeBatches(files, toRelay);
            // This folder's own peak, checked before anything is downloaded: its largest batches
            // that can be in flight together. Each batch checks again as it starts, since other
            // folders of the job are staging too.
            _staging.EnsureSpaceFor(batches
                .Select(batch => BytesOf(files, batch))
                .OrderDescending()
                .Take(_batchConcurrency)
                .Sum());

            await Task.WhenAll(batches.Select(batch => RunBatchAsync(files, batch, destinationParentPath, strategy, results)));
            return results!;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Cancel();
            throw;
        }
    }

    private static long BytesOf(IReadOnlyList<DriveItem> files, List<int> batch) => batch.Sum(index => files[index].Size ?? 0);

    private async Task RunBatchAsync(IReadOnlyList<DriveItem> files, List<int> batch, string destinationParentPath, UploadConflictStrategy strategy, RelayFileResult?[] results)
    {
        await _batches.WaitAsync(CancellationToken);
        try
        {
            _staging.EnsureSpaceFor(BytesOf(files, batch));
            await RelayBatchAsync(files, batch, destinationParentPath, strategy, results);
        }
        finally
        {
            _batches.Release();
        }
    }

    /// <summary>
    /// §2.2 step 1 and §2.5: fills in a Skipped result for each file that must not be attempted and
    /// returns the indices of the rest. Names are judged against the destination's rules, since that
    /// is where they have to fit, and against this machine's, since the file is staged here.
    /// </summary>
    private static List<int> SkipWhatCannotBeRelayed(ICloudDriveProvider source, IReadOnlyList<DriveItem> files, ICloudDriveProvider destination, RelayFileResult?[] results)
    {
        var candidates = new List<int>();
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file.IsRemoteOnlyDocument)
            {
                results[i] = new RelayFileResult(file, RelayOutcome.Skipped, RelaySkipReason.RemoteOnlyDocument);
            }
            else if (!source.Paths.IsRemoteNameMappableLocally(file.Name) || !destination.Paths.IsLocalNameMappableRemotely(file.Name))
            {
                results[i] = new RelayFileResult(file, RelayOutcome.Skipped, RelaySkipReason.NameNotAllowed);
            }
            else
            {
                candidates.Add(i);
            }
        }

        // Every member of a colliding group is skipped, not just the second: which one "wins" would
        // otherwise depend on listing order, and could flip between runs.
        var toRelay = new List<int>(candidates.Count);
        foreach (var group in candidates.GroupBy(index => files[index].Name, StringComparer.FromComparison(destination.Paths.Comparison)))
        {
            var members = group.ToList();
            if (members.Count == 1)
            {
                toRelay.Add(members[0]);
                continue;
            }

            foreach (var index in members)
            {
                results[index] = new RelayFileResult(files[index], RelayOutcome.Skipped, RelaySkipReason.NameCollision);
            }
        }

        toRelay.Sort();
        return toRelay;
    }

    private List<List<int>> MakeBatches(IReadOnlyList<DriveItem> files, List<int> toRelay)
    {
        var batches = new List<List<int>>();
        var current = new List<int>();
        long currentBytes = 0;
        foreach (var index in toRelay)
        {
            var size = files[index].Size ?? 0;
            if (current.Count > 0 && (current.Count >= _options.MaxFilesPerBatch || currentBytes + size > _options.MaxBytesPerBatch))
            {
                batches.Add(current);
                current = [];
                currentBytes = 0;
            }

            current.Add(index);
            currentBytes += size;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }

    private async Task RelayBatchAsync(
        IReadOnlyList<DriveItem> files,
        List<int> batch,
        string destinationParentPath,
        UploadConflictStrategy strategy,
        RelayFileResult?[] results)
    {
        var cancellationToken = CancellationToken;
        var folder = _staging.CreateBatchFolder();
        try
        {
            var downloads = await TransferAsync(_source, _sourceCalls, batch.Select(index => files[index].Path).ToList(),
                paths => _source.Operations.DownloadBatchAsync(paths, folder, cancellationToken));
            var staged = new List<(int Index, string LocalPath, string? DestinationHash)>();
            for (var k = 0; k < batch.Count; k++)
            {
                var index = batch[k];
                var file = files[index];
                if (!downloads[k].Succeeded)
                {
                    results[index] = new RelayFileResult(file, RelayOutcome.Failed, Error: LocalizedText.Verbatim(downloads[k].Error));
                    continue;
                }

                var prepared = await PrepareStagedFileAsync(_source, file, Path.Combine(folder, file.Name), _destination, cancellationToken);
                if (prepared.Error is not null)
                {
                    results[index] = new RelayFileResult(file, RelayOutcome.Failed, Error: prepared.Error.Value);
                    continue;
                }

                staged.Add((index, Path.Combine(folder, file.Name), prepared.DestinationHash));
            }

            if (staged.Count == 0)
            {
                return;
            }

            var uploads = await TransferAsync(_destination, _destinationCalls, staged.Select(s => s.LocalPath).ToList(),
                paths => _destination.Operations.UploadBatchAsync(paths, destinationParentPath, strategy, cancellationToken));

            // §2.2 step 7. Proton's listing is served from a cache it never revalidates
            // (docs/archive/PLAN-LOCAL-SYNC.md Appendix A #16), so it is dropped before looking.
            if (_destination.RemoteView is { } remoteView)
            {
                await remoteView.ResetRemoteCacheAsync(cancellationToken);
            }

            var listing = await CallAsync(_destinationCalls, () => _destination.Operations.ListFolderAsync(destinationParentPath, cancellationToken));
            for (var k = 0; k < staged.Count; k++)
            {
                var (index, localPath, destinationHash) = staged[k];
                results[index] = uploads[k].Succeeded
                    ? Confirm(files[index], new FileInfo(localPath).Length, destinationHash, _destination, listing, strategy)
                    : new RelayFileResult(files[index], RelayOutcome.Failed, Error: LocalizedText.Verbatim(uploads[k].Error));
            }
        }
        finally
        {
            RelayStaging.DeleteBatchFolder(folder);
        }
    }

    /// <summary>
    /// A provider that <see cref="ProviderCapabilities.BatchesTransfers"/> gets the whole list in one
    /// call; any other gets one call per file, side by side, each holding one of its call slots.
    /// Results come back in the order of <paramref name="paths"/>.
    /// </summary>
    private async Task<IReadOnlyList<FileTransferResult>> TransferAsync(
        ICloudDriveProvider provider,
        SemaphoreSlim calls,
        IReadOnlyList<string> paths,
        Func<IReadOnlyList<string>, Task<IReadOnlyList<FileTransferResult>>> transfer)
    {
        if (provider.Capabilities.BatchesTransfers || paths.Count == 1)
        {
            return await CallAsync(calls, () => transfer(paths));
        }

        var each = await Task.WhenAll(paths.Select(path => CallAsync(calls, () => transfer([path]))));
        return each.Select(result => result.Single()).ToList();
    }

    /// <summary>
    /// One provider call in one of its slots. A failure stops the job at once rather than when the
    /// folder's other calls finish: the files still queued would only fail the same way.
    /// </summary>
    private async Task<T> CallAsync<T>(SemaphoreSlim calls, Func<Task<T>> call)
    {
        await calls.WaitAsync(CancellationToken);
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Cancel();
            throw;
        }
        finally
        {
            calls.Release();
        }
    }

    /// <summary>
    /// §2.2 steps 2–5 for one downloaded file: it is there, its bytes match the source's hash, it
    /// carries the source's modified time, and its hash in the destination's algorithm is known.
    /// </summary>
    private static async Task<(LocalizedText? Error, string? DestinationHash)> PrepareStagedFileAsync(
        ICloudDriveProvider source, DriveItem file, string localPath, ICloudDriveProvider destination, CancellationToken cancellationToken)
    {
        // Proton reports success for a node its `download` skipped (Appendix A #17 of
        // docs/archive/PLAN-LOCAL-SYNC.md), so a success alone doesn't mean there is a file.
        if (!File.Exists(localPath))
        {
            return (LocalizedText.Of(StringKeys.Error.RelayNotDownloaded), null);
        }

        if (file.ContentHash is not null && ContentHashers.For(source.Capabilities.RemoteHash) is { } sourceHasher)
        {
            var downloaded = await sourceHasher.ComputeAsync(localPath, cancellationToken);
            if (!string.Equals(downloaded, file.ContentHash, StringComparison.Ordinal))
            {
                return (LocalizedText.Of(StringKeys.Error.RelaySourceHashMismatch), null);
            }
        }

        if (file.ModifiedAt is { } modifiedAt)
        {
            File.SetLastWriteTimeUtc(localPath, modifiedAt.UtcDateTime);
        }

        var destinationHash = ContentHashers.For(destination.Capabilities.RemoteHash) is { } destinationHasher
            ? await destinationHasher.ComputeAsync(localPath, cancellationToken)
            : null;
        return (null, destinationHash);
    }

    /// <summary>
    /// §2.2 step 7: the destination lists the file, with the content that was uploaded. Compared by
    /// hash when both sides have one, otherwise by size. Under Skip a mismatch means the destination
    /// kept a different file it already had, which is a skip, not a failure. Under KeepBoth the
    /// upload may have landed under another name, so it is found by its hash instead.
    /// </summary>
    private static RelayFileResult Confirm(
        DriveItem file, long stagedLength, string? destinationHash, ICloudDriveProvider destination, IReadOnlyList<DriveItem> listing, UploadConflictStrategy strategy)
    {
        var algorithm = destinationHash is null ? RemoteHashAlgorithm.None : destination.Capabilities.RemoteHash;
        var relayed = new RelayFileResult(file, RelayOutcome.Relayed, DestinationHash: destinationHash, DestinationHashAlgorithm: algorithm);

        if (strategy == UploadConflictStrategy.KeepBoth && destinationHash is not null)
        {
            return listing.Any(item => !item.IsFolder && string.Equals(item.ContentHash, destinationHash, StringComparison.Ordinal))
                ? relayed
                : new RelayFileResult(file, RelayOutcome.Failed, Error: LocalizedText.Of(StringKeys.Error.RelayMissingAfterUpload));
        }

        var landed = listing.FirstOrDefault(item => !item.IsFolder && string.Equals(item.Name, file.Name, destination.Paths.Comparison));
        if (landed is null)
        {
            return new RelayFileResult(file, RelayOutcome.Failed, Error: LocalizedText.Of(StringKeys.Error.RelayMissingAfterUpload));
        }

        var matches = destinationHash is not null && landed.ContentHash is not null
            ? string.Equals(landed.ContentHash, destinationHash, StringComparison.Ordinal)
            : landed.Size is null || landed.Size == stagedLength;
        if (matches || strategy == UploadConflictStrategy.KeepBoth)
        {
            return relayed;
        }

        return strategy == UploadConflictStrategy.Skip
            ? new RelayFileResult(file, RelayOutcome.Skipped, RelaySkipReason.AlreadyExists)
            : new RelayFileResult(file, RelayOutcome.Failed, Error: LocalizedText.Of(StringKeys.Error.RelayDestinationDiffers));
    }
}
