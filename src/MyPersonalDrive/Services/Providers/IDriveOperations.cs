using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// The provider-neutral catalog of remote file operations — what
/// <c>Providers.Proton.ProtonDriveService</c> used to expose directly to every consumer.
/// One method per operation, same argument order as before, so lifting a caller onto this
/// interface is a type change, not a redesign. See docs/PLAN-CLOUD-PROVIDERS.md §2.2.
/// </summary>
public interface IDriveOperations
{
    Task<IReadOnlyList<DriveItem>> ListFolderAsync(string path, CancellationToken cancellationToken = default);

    Task DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken = default);

    Task UploadFilesAsync(
        IReadOnlyList<string> localPaths,
        string parentPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.None,
        CancellationToken cancellationToken = default);

    Task TrashItemAsync(string path, CancellationToken cancellationToken = default);

    Task RenameItemAsync(string path, string newName, CancellationToken cancellationToken = default);

    Task CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default);

    Task MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken = default);

    Task CopyItemAsync(string sourcePath, string targetParentPath, string? newName = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a shareable link for the item, when the provider's
    /// <see cref="ProviderCapabilities.SupportsShareLinks"/> is true. Callers must gate on that
    /// capability rather than on catching a failure here — a provider that doesn't support this
    /// (Proton's CLI has no such command) throws <see cref="DriveException"/> unconditionally, the
    /// same way <c>Providers.Generic.GenericCloudDriveProvider</c> reports every unimplemented
    /// operation.
    /// </summary>
    Task<string> CreateShareLinkAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads several files into one folder and reports each one, instead of one failure for the
    /// lot (docs/archive/PLAN-CLOUD-TRANSFER.md §2.3). Throws only for what fails every file alike — see
    /// <see cref="DriveBatch.IsPerFileFailure"/>. The default is one <see cref="UploadFilesAsync"/>
    /// per file; Proton overrides it with one CLI call, since its cost is the process start.
    /// <see cref="UploadFilesAsync"/> keeps throwing on any failure, for the callers that rely on that.
    /// </summary>
    Task<IReadOnlyList<FileTransferResult>> UploadBatchAsync(
        IReadOnlyList<string> localPaths,
        string parentPath,
        UploadConflictStrategy strategy = UploadConflictStrategy.None,
        CancellationToken cancellationToken = default)
        => DriveBatch.PerFileAsync(localPaths, path => UploadFilesAsync([path], parentPath, strategy, cancellationToken), cancellationToken);

    /// <summary>
    /// Downloads several files into one local folder and reports each one; same contract as
    /// <see cref="UploadBatchAsync"/>. A success means the provider reported none: a caller that needs
    /// the file checks it is there (Proton skips some nodes and still reports success, Appendix A #17
    /// of docs/archive/PLAN-LOCAL-SYNC.md).
    /// </summary>
    Task<IReadOnlyList<FileTransferResult>> DownloadBatchAsync(
        IReadOnlyList<string> paths,
        string localFolder,
        CancellationToken cancellationToken = default)
        => DriveBatch.PerFileAsync(paths, path => DownloadFileAsync(path, localFolder, cancellationToken), cancellationToken);
}

/// <summary>The shared per-file loop behind the batch methods of <see cref="IDriveOperations"/>.</summary>
public static class DriveBatch
{
    /// <summary>
    /// Runs <paramref name="transferOne"/> for each path in order and records its failure against
    /// that path, unless the failure is one every other file would hit too (signed out, offline,
    /// out of space, throttled): that one is rethrown, since carrying on would only repeat it.
    /// </summary>
    public static async Task<IReadOnlyList<FileTransferResult>> PerFileAsync(
        IReadOnlyList<string> paths, Func<string, Task> transferOne, CancellationToken cancellationToken)
    {
        var results = new List<FileTransferResult>(paths.Count);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await transferOne(path);
                results.Add(new FileTransferResult(path));
            }
            catch (DriveException ex) when (IsPerFileFailure(ex.Kind))
            {
                results.Add(new FileTransferResult(path, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // OneDrive and Google open the local file themselves: a missing or unreadable one
                // surfaces as an IO exception, not a DriveException.
                results.Add(new FileTransferResult(path, ex.Message));
            }
        }

        return results;
    }

    /// <summary>True for a failure that belongs to one file; false for one that would fail them all.</summary>
    public static bool IsPerFileFailure(DriveErrorKind kind) => kind is not (
        DriveErrorKind.NotAuthenticated
        or DriveErrorKind.Network
        or DriveErrorKind.Timeout
        or DriveErrorKind.Quota
        or DriveErrorKind.RateLimited
        or DriveErrorKind.Busy);
}

public static class DriveOperationsExtensions
{
    /// <summary>Single-item convenience over <see cref="IDriveOperations.MoveItemsAsync"/>.</summary>
    public static Task MoveItemAsync(this IDriveOperations operations, string path, string targetParentPath, CancellationToken cancellationToken = default)
        => operations.MoveItemsAsync([path], targetParentPath, cancellationToken);
}
