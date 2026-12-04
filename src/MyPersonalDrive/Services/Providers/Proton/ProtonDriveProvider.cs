using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Services.Providers.Proton;

/// <summary>
/// Adapts <see cref="ProtonDriveService"/> — the CLI-process boundary — to
/// <see cref="ICloudDriveProvider"/>. This is the only place that knows Proton's operations map
/// 1:1 onto the interface; everything else in the app talks to the facade.
/// See docs/PLAN-CLOUD-PROVIDERS.md P1.
/// </summary>
public sealed class ProtonDriveProvider : ICloudDriveProvider, IDriveOperations, IDriveAuthenticator, IRemoteViewInvalidator, IProviderDiagnostics, IStorageUsageSource
{
    private readonly ProtonDriveService _service;
    private readonly ProtonPathSyntax _paths = new();

    public ProtonDriveProvider(ProtonDriveService service)
    {
        _service = service;
        _service.CommandStarted += (_, args) =>
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Started, args.CommandText, Text: null, IsError: false, ExitCode: null, Duration: null));
        _service.CommandOutput += (_, args) =>
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Output, Label: null, args.Text, args.IsError, ExitCode: null, Duration: null));
        _service.CommandFinished += (_, args) =>
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, args.CommandText, Text: null, IsError: !args.Succeeded, args.ExitCode, Duration: null));
        _service.ListingParseWarning += (_, warning) => ListingParseWarning?.Invoke(this, warning);
    }

    public ProviderId Id => ProviderId.Proton;

    public string DisplayName => "Proton Drive";

    /// <summary>
    /// Capabilities as verified against the CLI in docs/archive/PLAN-LOCAL-SYNC.md Appendix A.
    /// <c>SupportsDelta</c> is false because `filesystem list` has no recursive/delta mode (#4);
    /// <c>RequiresRemoteViewInvalidation</c> is true because of the stale-cache behavior in #16;
    /// <c>UploadKeepsModificationTime</c> is true because the CLI records the local file's own
    /// modified time as <c>claimedModificationTime</c> (Appendix A #7, re-verified on 0.9.0 in #17);
    /// <c>BatchesTransfers</c> is true because a call's cost is the process start (#11a), not the files.
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RemoteHash: RemoteHashAlgorithm.Sha1,
        SupportsServerSideMove: true,
        SupportsServerSideCopy: true,
        CopyIsAsynchronous: false,
        SupportsBatchMove: true,
        SupportsDelta: false,
        RequiresRemoteViewInvalidation: true,
        MaxSingleShotUploadBytes: null,
        UploadChunkSizeBytes: null,
        MaxRecommendedConcurrency: 8,
        UploadKeepsModificationTime: true,
        SupportsShareLinks: false,
        BatchesTransfers: true);

    public IDriveOperations Operations => this;

    public IDriveAuthenticator Auth => this;

    public IProviderPathSyntax Paths => _paths;

    public IRemoteViewInvalidator? RemoteView => this;

    public IProviderDiagnostics? Diagnostics => this;

    /// <summary>Usage only: the CLI has no account/quota command, so there is no total to report.</summary>
    public IStorageUsageSource? StorageUsage => this;

    /// <summary>The CLI has no delta/events command (docs/archive/PLAN-LOCAL-SYNC.md §6.2/Appendix A, docs/PLAN-CLOUD-PROVIDERS.md P8).</summary>
    public IDeltaSource? DeltaSource => null;

    /// <summary>The CLI has no thumbnail endpoint; a full download per image is out of scope (docs/archive/PLAN-THUMBNAILS.md §4).</summary>
    public IThumbnailSource? Thumbnails => null;

    public event EventHandler<ProviderActivity>? Activity;
    public event EventHandler<string>? ListingParseWarning;

    Task<IReadOnlyList<DriveItem>> IDriveOperations.ListFolderAsync(string path, CancellationToken cancellationToken)
        => _service.LoadFolderAsync(path, cancellationToken);

    Task IDriveOperations.DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken)
        => _service.DownloadFileAsync(path, localFolder, cancellationToken);

    Task IDriveOperations.UploadFilesAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy, CancellationToken cancellationToken)
        => _service.UploadFilesAsync(localPaths, parentPath, strategy, cancellationToken);

    /// <summary>One CLI process for the whole batch instead of the default one per file — the process start is Proton's cost (docs/archive/PLAN-CLOUD-TRANSFER.md A6).</summary>
    Task<IReadOnlyList<FileTransferResult>> IDriveOperations.UploadBatchAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy, CancellationToken cancellationToken)
        => _service.UploadBatchAsync(localPaths, parentPath, strategy, cancellationToken);

    Task<IReadOnlyList<FileTransferResult>> IDriveOperations.DownloadBatchAsync(IReadOnlyList<string> paths, string localFolder, CancellationToken cancellationToken)
        => _service.DownloadBatchAsync(paths, localFolder, cancellationToken);

    Task IDriveOperations.TrashItemAsync(string path, CancellationToken cancellationToken)
        => _service.TrashItemAsync(path, cancellationToken);

    Task IDriveOperations.RenameItemAsync(string path, string newName, CancellationToken cancellationToken)
        => _service.RenameItemAsync(path, newName, cancellationToken);

    Task IDriveOperations.CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken)
        => _service.CreateFolderAsync(parentPath, name, cancellationToken);

    Task IDriveOperations.MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken)
        => _service.MoveItemsAsync(paths, targetParentPath, cancellationToken);

    Task IDriveOperations.CopyItemAsync(string sourcePath, string targetParentPath, string? newName, CancellationToken cancellationToken)
        => _service.CopyItemAsync(sourcePath, targetParentPath, newName, cancellationToken);

    /// <summary>Proton's CLI has no command to generate a share link — Capabilities.SupportsShareLinks is false, so the UI never lets this actually be called; this exists only to satisfy the interface.</summary>
    Task<string> IDriveOperations.CreateShareLinkAsync(string path, CancellationToken cancellationToken)
        => throw new DriveException(nameof(ProtonDriveProvider), -1, string.Empty, string.Empty,
            "The Proton Drive CLI has no command for generating a sharing link.", DriveErrorKind.Unknown) { Detail = LocalizedText.Of(StringKeys.Error.CliNoShareLinkCommand) };

    Task IDriveAuthenticator.AuthenticateAsync(CancellationToken cancellationToken)
        => _service.AuthenticateAsync(cancellationToken);

    Task IDriveAuthenticator.LogoutAsync(CancellationToken cancellationToken)
        => _service.LogoutAsync(cancellationToken);

    Task IRemoteViewInvalidator.ResetRemoteCacheAsync(CancellationToken cancellationToken)
        => _service.ResetRemoteCacheAsync(cancellationToken);

    Task<string?> IProviderDiagnostics.GetVersionAsync(CancellationToken cancellationToken)
        => _service.GetCliVersionAsync(cancellationToken);

    async Task<StorageUsage> IStorageUsageSource.GetStorageUsageAsync(CancellationToken cancellationToken)
        => new(await _service.GetTotalSizeAsync("/my-files", cancellationToken), TotalBytes: null);
}
