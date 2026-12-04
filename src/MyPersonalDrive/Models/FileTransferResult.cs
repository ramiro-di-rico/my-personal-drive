namespace MyPersonalDrive.Models;

/// <summary>
/// One file's outcome in a batch transfer (<c>IDriveOperations.UploadBatchAsync</c>/
/// <c>DownloadBatchAsync</c>). <paramref name="Path"/> is the path exactly as the caller passed it:
/// the local path for an upload, the remote path for a download. See
/// docs/archive/PLAN-CLOUD-TRANSFER.md §2.3.
/// </summary>
/// <param name="Error">Why this file failed, as the provider worded it; null when it succeeded.</param>
public sealed record FileTransferResult(string Path, string? Error = null)
{
    public bool Succeeded => Error is null;
}
