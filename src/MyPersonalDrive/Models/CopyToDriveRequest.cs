using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Models;

/// <summary>What the "Copy to another drive" dialog returns: where to copy, and what to do with a name that is already there (docs/archive/PLAN-CLOUD-TRANSFER.md T2).</summary>
/// <param name="KeepInSync">Also create a drive-to-drive pair from the copied folder to its copy (T3c). Only offered for a single folder.</param>
/// <param name="MirrorDeletes">For that pair: whether something removed at the source goes to the destination's trash.</param>
public sealed record CopyToDriveRequest(ProviderId Destination, string Path, UploadConflictStrategy Strategy, bool KeepInSync = false, bool MirrorDeletes = true);
