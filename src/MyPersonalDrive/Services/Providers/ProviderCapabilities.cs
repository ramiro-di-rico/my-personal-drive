using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// What a provider's backend actually supports, so callers stop assuming Proton-CLI-shaped
/// behavior is universal. See docs/PLAN-CLOUD-PROVIDERS.md §2.5.
/// </summary>
/// <param name="UploadKeepsModificationTime">
/// True when an uploaded file's remote modified time is the local file's, not the upload time —
/// however the provider gets there: OneDrive sends <c>fileSystemInfo</c>, Google sends
/// <c>modifiedTime</c>, and Proton's CLI reads it off the local file itself. A drive-to-drive
/// transfer relies on it to carry a file's modified time across, by stamping the staged copy
/// before uploading it (docs/PLAN-CLOUD-TRANSFER.md A2/A5).
/// </param>
public sealed record ProviderCapabilities(
    RemoteHashAlgorithm RemoteHash,
    bool SupportsServerSideMove,
    bool SupportsServerSideCopy,
    bool CopyIsAsynchronous,
    bool SupportsBatchMove,
    bool SupportsDelta,
    bool RequiresRemoteViewInvalidation,
    long? MaxSingleShotUploadBytes,
    long? UploadChunkSizeBytes,
    int MaxRecommendedConcurrency,
    bool UploadKeepsModificationTime,
    bool SupportsShareLinks);
