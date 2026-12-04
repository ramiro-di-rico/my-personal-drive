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
/// before uploading it (docs/archive/PLAN-CLOUD-TRANSFER.md A2/A5).
/// </param>
/// <param name="BatchesTransfers">
/// True when one call that moves many files costs about the same as one that moves a single file:
/// Proton's, where each call is a CLI process start (docs/archive/PLAN-LOCAL-SYNC.md Appendix A #11a). A
/// drive-to-drive transfer hands such a provider a whole batch at once, and any other provider one
/// call per file, several side by side (docs/archive/PLAN-CLOUD-TRANSFER.md §2.3).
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
    bool SupportsShareLinks,
    bool BatchesTransfers = false);
