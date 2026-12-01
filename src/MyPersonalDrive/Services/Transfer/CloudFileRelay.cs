using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>Batch limits for <see cref="CloudFileRelay"/>. See docs/PLAN-CLOUD-TRANSFER.md §2.3/§2.4.</summary>
/// <param name="MaxFilesPerBatch">How many files share one download and one upload call.</param>
/// <param name="MaxBytesPerBatch">How many bytes one batch may stage; a single larger file still gets a batch of its own.</param>
/// <param name="MaxConcurrency">Batches in flight at once; null means the lower of the two providers' <see cref="ProviderCapabilities.MaxRecommendedConcurrency"/>.</param>
public sealed record RelayOptions(int MaxFilesPerBatch = 32, long MaxBytesPerBatch = 256L * 1024 * 1024, int? MaxConcurrency = null);

/// <summary>
/// Copies files from one provider to another through a local staging folder that it empties as it
/// goes, so the machine running it keeps nothing (docs/PLAN-CLOUD-TRANSFER.md T1). For each file:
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
    /// Relays <paramref name="files"/> into <paramref name="destinationParentPath"/>. Returns one
    /// result per file, in the same order. A failure that would hit every file (signed out,
    /// offline, out of quota) is thrown instead, as is not having the disk space to stage.
    /// </summary>
    /// <param name="files">Files only, as listed by <paramref name="source"/>. Folders are the caller's to create.</param>
    /// <param name="strategy">What to do when the destination already has the name. Skip (the default) makes a re-run a cheap resume.</param>
    public async Task<IReadOnlyList<RelayFileResult>> RelayAsync(
        ICloudDriveProvider source,
        IReadOnlyList<DriveItem> files,
        ICloudDriveProvider destination,
        string destinationParentPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.Skip,
        CancellationToken cancellationToken = default)
    {
        if (files.Any(file => file.IsFolder))
        {
            throw new ArgumentException("Only files can be relayed; create folders at the destination first.", nameof(files));
        }

        var results = new RelayFileResult?[files.Count];
        var toRelay = SkipWhatCannotBeRelayed(source, files, destination, results);
        if (toRelay.Count == 0)
        {
            return results!;
        }

        var batches = MakeBatches(files, toRelay);
        var concurrency = Math.Max(1, _options.MaxConcurrency
            ?? Math.Min(source.Capabilities.MaxRecommendedConcurrency, destination.Capabilities.MaxRecommendedConcurrency));
        // Peak staging use: the largest batches that can be in flight together.
        _staging.EnsureSpaceFor(batches
            .Select(batch => batch.Sum(index => files[index].Size ?? 0))
            .OrderDescending()
            .Take(concurrency)
            .Sum());

        using var gate = new SemaphoreSlim(concurrency);
        await Task.WhenAll(batches.Select(async batch =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                await RelayBatchAsync(source, files, batch, destination, destinationParentPath, strategy, results, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }));

        return results!;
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
        ICloudDriveProvider source,
        IReadOnlyList<DriveItem> files,
        List<int> batch,
        ICloudDriveProvider destination,
        string destinationParentPath,
        UploadConflictStrategy strategy,
        RelayFileResult?[] results,
        CancellationToken cancellationToken)
    {
        var folder = _staging.CreateBatchFolder();
        try
        {
            var downloads = await source.Operations.DownloadBatchAsync(batch.Select(index => files[index].Path).ToList(), folder, cancellationToken);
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

                var prepared = await PrepareStagedFileAsync(source, file, Path.Combine(folder, file.Name), destination, cancellationToken);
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

            var uploads = await destination.Operations.UploadBatchAsync(staged.Select(s => s.LocalPath).ToList(), destinationParentPath, strategy, cancellationToken);

            // §2.2 step 7. Proton's listing is served from a cache it never revalidates
            // (docs/PLAN-LOCAL-SYNC.md Appendix A #16), so it is dropped before looking.
            if (destination.RemoteView is { } remoteView)
            {
                await remoteView.ResetRemoteCacheAsync(cancellationToken);
            }

            var listing = await destination.Operations.ListFolderAsync(destinationParentPath, cancellationToken);
            for (var k = 0; k < staged.Count; k++)
            {
                var (index, localPath, destinationHash) = staged[k];
                results[index] = uploads[k].Succeeded
                    ? Confirm(files[index], new FileInfo(localPath).Length, destinationHash, destination, listing, strategy)
                    : new RelayFileResult(files[index], RelayOutcome.Failed, Error: LocalizedText.Verbatim(uploads[k].Error));
            }
        }
        finally
        {
            RelayStaging.DeleteBatchFolder(folder);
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
        // docs/PLAN-LOCAL-SYNC.md), so a success alone doesn't mean there is a file.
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
