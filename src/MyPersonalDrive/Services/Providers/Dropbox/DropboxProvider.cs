using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The Dropbox backend (docs/PLAN-CLOUD-PROVIDERS.md §9, P11): the authenticator, the HTTP client and the operations
/// behind one <see cref="ICloudDriveProvider"/>. Same shape as <see cref="GoogleDrive.GoogleDriveProvider"/>. Dropbox
/// has no delta source, no cached remote view to invalidate and no diagnostics, so those three are null (§9.6, §9.8).
/// </summary>
public sealed class DropboxProvider : ICloudDriveProvider, IDisposable
{
    private readonly DropboxAuthenticator _authenticator;
    private readonly DropboxHttpClient _http;
    private readonly DropboxOperations _operations;
    private readonly DropboxPathSyntax _paths = new();

    public DropboxProvider(DropboxAuthenticator authenticator, DropboxHttpClient http)
    {
        _authenticator = authenticator;
        _http = http;
        _operations = new DropboxOperations(http);

        _authenticator.Activity += (_, activity) => Activity?.Invoke(this, activity);
        _http.Activity += (_, activity) => Activity?.Invoke(this, activity);
    }

    public ProviderId Id => ProviderId.Dropbox;

    public string DisplayName => "Dropbox";

    /// <summary>§9.6 (D6). Each value is the plan's, and the reason for it is there.</summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RemoteHash: RemoteHashAlgorithm.DropboxContentHash,
        SupportsServerSideMove: true,
        SupportsServerSideCopy: true,
        CopyIsAsynchronous: false,
        SupportsBatchMove: false,
        SupportsDelta: false,
        RequiresRemoteViewInvalidation: false,
        MaxSingleShotUploadBytes: DropboxOperations.SingleShotMaxBytes,
        UploadChunkSizeBytes: DropboxOperations.UploadChunkBytes,
        MaxRecommendedConcurrency: 4,
        UploadKeepsModificationTime: true,
        SupportsShareLinks: true);

    public IDriveOperations Operations => _operations;

    public IDriveAuthenticator Auth => _authenticator;

    public IProviderPathSyntax Paths => _paths;

    public IRemoteViewInvalidator? RemoteView => null;

    public IProviderDiagnostics? Diagnostics => null;

    public IStorageUsageSource? StorageUsage => _operations;

    public IThumbnailSource? Thumbnails => _operations;

    public IDeltaSource? DeltaSource => null;

    public event EventHandler<ProviderActivity>? Activity;

    /// <summary>
    /// Part of <see cref="ICloudDriveProvider"/> for the CLI's text-parsing fallback. Dropbox's JSON is typed, so nothing
    /// ever raises it; the accessors do nothing, which also keeps an event nobody raises from being a build warning.
    /// </summary>
    public event EventHandler<string>? ListingParseWarning
    {
        add { }
        remove { }
    }

    public void Dispose() => _http.Dispose();
}
