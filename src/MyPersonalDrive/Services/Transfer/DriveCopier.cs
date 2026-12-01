using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services.Transfer;

/// <summary>How far a <see cref="DriveCopier"/> job has got: files settled out of those found so far.</summary>
public readonly record struct DriveCopyProgress(int FilesDone, int FilesFound);

/// <summary>
/// "Copy to another drive" (docs/PLAN-CLOUD-TRANSFER.md T2): copies a selection of files and folders
/// from one provider into a folder on another, keeping the folder structure. Folders are created at
/// the destination top-down, or reused when the destination already has one by that name, so a
/// re-run continues where the last one stopped instead of creating a second tree (Google Drive
/// would otherwise accept a duplicate folder name). Each folder's files go through
/// <see cref="CloudFileRelay"/> in one call.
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
    /// failed folder carries <see cref="DriveItem.IsFolder"/>, and nothing under it is attempted).
    /// A failure that would hit everything (signed out, offline, out of quota or disk space) is
    /// thrown instead.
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
        var job = new Job(_relay, source, destination, strategy, progress, cancellationToken);
        await job.CopyLevelAsync(selection, destinationPath);
        return job.Results;
    }

    private sealed class Job(
        CloudFileRelay relay,
        ICloudDriveProvider source,
        ICloudDriveProvider destination,
        UploadConflictStrategy strategy,
        IProgress<DriveCopyProgress>? progress,
        CancellationToken cancellationToken)
    {
        private int _filesFound;
        private int _filesDone;

        public List<RelayFileResult> Results { get; } = [];

        /// <summary>One level: this level's files into <paramref name="destinationPath"/>, then each folder, depth first.</summary>
        public async Task CopyLevelAsync(IReadOnlyList<DriveItem> items, string destinationPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = items.Where(item => !item.IsFolder).ToList();
            var folders = items.Where(item => item.IsFolder).ToList();

            if (files.Count > 0)
            {
                _filesFound += files.Count;
                progress?.Report(new DriveCopyProgress(_filesDone, _filesFound));
                Results.AddRange(await relay.RelayAsync(source, files, destination, destinationPath, strategy, cancellationToken));
                _filesDone += files.Count;
                progress?.Report(new DriveCopyProgress(_filesDone, _filesFound));
            }

            if (folders.Count == 0)
            {
                return;
            }

            var existing = await destination.Operations.ListFolderAsync(destinationPath, cancellationToken);
            foreach (var group in folders.GroupBy(folder => folder.Name, StringComparer.FromComparison(destination.Paths.Comparison)))
            {
                var members = group.ToList();
                if (members.Count > 1)
                {
                    // Two source folders that would land on one destination folder (case-only
                    // differences going to OneDrive, Google's duplicate names) would merge their
                    // files unpredictably; neither is copied, as the relay does for files.
                    Results.AddRange(members.Select(folder => new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.NameCollision)));
                    continue;
                }

                await CopyFolderAsync(members[0], destinationPath, existing);
            }
        }

        private async Task CopyFolderAsync(DriveItem folder, string destinationParent, IReadOnlyList<DriveItem> existing)
        {
            if (!destination.Paths.IsLocalNameMappableRemotely(folder.Name))
            {
                Results.Add(new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.NameNotAllowed));
                return;
            }

            var clash = existing.FirstOrDefault(item => string.Equals(item.Name, folder.Name, destination.Paths.Comparison));
            if (clash is { IsFolder: false })
            {
                // A file already has this folder's name at the destination; nothing to merge into.
                Results.Add(new RelayFileResult(folder, RelayOutcome.Skipped, RelaySkipReason.AlreadyExists));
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
                    await destination.Operations.CreateFolderAsync(destinationParent, folder.Name, cancellationToken);
                }
                catch (DriveException ex) when (DriveBatch.IsPerFileFailure(ex.Kind))
                {
                    Results.Add(new RelayFileResult(folder, RelayOutcome.Failed, Error: LocalizedText.Verbatim(ex.Message)));
                    return;
                }

                target = destination.Paths.Combine(destinationParent, folder.Name);
            }

            var children = await source.Operations.ListFolderAsync(folder.Path, cancellationToken);
            await CopyLevelAsync(children, target);
        }
    }
}
