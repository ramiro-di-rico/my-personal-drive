namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// What the account's storage looks like according to the provider itself. <paramref name="TotalBytes"/>
/// is null when the backend reports usage but not a limit (Proton's CLI, an unlimited Google
/// Workspace plan) — the header then shows "X used" instead of "X of Y".
/// </summary>
public sealed record StorageUsage(long UsedBytes, long? TotalBytes);

/// <summary>
/// Optional capability: ask the backend how much of the account is in use. Present on
/// <see cref="ICloudDriveProvider.StorageUsage"/> only for providers that can answer — OneDrive
/// (Graph <c>drive.quota</c>), Google Drive (<c>about.storageQuota</c>) and Proton (the CLI's
/// <c>filesystem size</c>). Nextcloud and S3 are still stubs and leave this null.
/// </summary>
public interface IStorageUsageSource
{
    Task<StorageUsage> GetStorageUsageAsync(CancellationToken cancellationToken = default);
}
