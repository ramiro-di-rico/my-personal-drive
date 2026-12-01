using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Models;

/// <summary>What the "Copy to another drive" dialog returns: where to copy, and what to do with a name that is already there (docs/PLAN-CLOUD-TRANSFER.md T2).</summary>
public sealed record CopyToDriveRequest(ProviderId Destination, string Path, UploadConflictStrategy Strategy);
