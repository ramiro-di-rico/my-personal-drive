using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>How far a <see cref="DriveCopier"/> job has got: files settled out of those found so far.</summary>
public readonly record struct DriveCopyProgress(int FilesDone, int FilesFound);

/// <summary>
/// "Copy to another drive" (docs/archive/PLAN-CLOUD-TRANSFER.md T2): copies a selection of files and folders
/// from one provider into a folder on another, keeping the folder structure. Folders are created at
/// the destination top-down, or reused when the destination already has one by that name, so a
/// re-run continues where the last one stopped instead of creating a second tree (Google Drive
/// would otherwise accept a duplicate folder name). Each folder's files go through one
/// <see cref="RelayJob"/>, and the walk doesn't wait for them: a folder's files are copied while the
/// walk lists and creates the next folders, several folders at once.
/// </summary>
public sealed class DriveCopier
{
    private readonly CloudFileRelay _relay;

    public DriveCopier(CloudFileRelay relay)
    {
        _relay = relay;
    }

    /// <summary>
    /// Returns one result per file found and one per folder that could not be copied (a skipped or
    /// failed folder carries <see cref="DriveItem.IsFolder"/>, and nothing under it is attempted),
    /// in the order the walk met them. A failure that would hit everything (signed out, offline,
    /// out of quota or disk space) is thrown instead.
    /// </summary>
    public async Task<IReadOnlyList<RelayFileResult>> CopyAsync(
        ICloudDriveProvider source,
        IReadOnlyList<DriveItem> selection,
        ICloudDriveProvider destination,
        string destinationPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.Skip,
        IProgress<DriveCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var relay = _relay.StartJob(source, destination, cancellationToken);
        var job = new Job(relay, source, destination, strategy, progress);
        try
        {
            await job.CopyLevelAsync(selection, destinationPath);
        }
        catch
        {
            // Stop the folders still copying and wait for them, so nothing is left staging. If one
            // of them is why the walk stopped (it cancels the job), its failure is the one thrown.
            relay.Cancel();
            await job.SettleAsync();
            throw;
        }

        return (await Task.WhenAll(job.Parts)).SelectMany(part => part).ToList();
    }

    private sealed class Job(
        RelayJob relay,
        ICloudDriveProvider source,
        ICloudDriveProvider destination,
        UploadConflictStrategy strategy,
        IProgress<DriveCopyProgress>? progress)
    {
        private readonly CancellationToken _cancellationToken = relay.CancellationToken;
        private int _filesFound;
        private int _filesDone;

        /// <summary>The results in walk order: a folder's relay still running, or results already known.</summary>
        public List<Task<IReadOnlyList<RelayFileResult>>> Parts { get; } = [];

        /// <summary>Waits for every relay started; rethrows a real failure, but not the cancellations it caused.</summary>
        public async Task SettleAsync()
        {
            try
            {
                await Task.WhenAll(Parts);
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>One level: this level's files into <paramref name="destinationPath"/>, then each folder, depth first.</summary>
        public async Task CopyLevelAsync(IReadOnlyList<DriveItem> items, string destinationPath)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var files = items.Where(item => !item.IsFolder).ToList();
            var folders = items.Where(item => item.IsFolder).ToList();

            if (files.Count > 0)
            {
                Interlocked.Add(ref _filesFound, files.Count);
                ReportProgress();
                Parts.Add(RelayAsync(files, destinationPath));
            }

            if (folders.Count == 0)
            {
                return;
            }

            var existing = await destination.Operations.ListFolderAsync(destinationPath, _cancellationToken);
            foreach (var group in folders.GroupBy(folder => folder.Name, StringComparer.FromComparison(destination.Paths.Comparison)))
            {
                var members = group.ToList();
                if (members.Count > 1)
                {
                    // Two source folders that would land on one destination folder (case-only
                    // differences going to OneDrive, Google's duplicate names) would merge their
                    // files unpredictably; neither is copied, as the relay does for files.
                    Done(members.Select(folder => new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.NameCollision)).ToList());
                    continue;
                }

                await CopyFolderAsync(members[0], destinationPath, existing);
            }
        }

        private async Task<IReadOnlyList<RelayFileResult>> RelayAsync(List<DriveItem> files, string destinationPath)
        {
            var results = await relay.RelayAsync(files, destinationPath, strategy);
            Interlocked.Add(ref _filesDone, files.Count);
            ReportProgress();
            return results;
        }

        private void ReportProgress() => progress?.Report(new DriveCopyProgress(Volatile.Read(ref _filesDone), Volatile.Read(ref _filesFound)));

        private void Done(IReadOnlyList<RelayFileResult> results) => Parts.Add(Task.FromResult(results));

        private async Task CopyFolderAsync(DriveItem folder, string destinationParent, IReadOnlyList<DriveItem> existing)
        {
            if (!destination.Paths.IsLocalNameMappableRemotely(folder.Name))
            {
                Done([new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.NameNotAllowed)]);
                return;
            }

            var clash = existing.FirstOrDefault(item => string.Equals(item.Name, folder.Name, destination.Paths.Comparison));
            if (clash is { IsFolder: false })
            {
                // A file already has this folder's name at the destination; nothing to merge into.
                Done([new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.AlreadyExists)]);
                return;
            }

            string target;
            if (clash is not null)
            {
                target = clash.Path;
            }
            else
            {
                try
                {
                    await destination.Operations.CreateFolderAsync(destinationParent, folder.Name, _cancellationToken);
                }
                catch (DriveException ex) when (DriveBatch.IsPerFileFailure(ex.Kind))
                {
                    Done([new RelayFileResult(folder, RelayOutcome.Failed, Error: LocalizedText.Verbatim(ex.Message))]);
                    return;
                }

                target = destination.Paths.Combine(destinationParent, folder.Name);
            }

            var children = await source.Operations.ListFolderAsync(folder.Path, _cancellationToken);
            await CopyLevelAsync(children, target);
        }
    }
}
