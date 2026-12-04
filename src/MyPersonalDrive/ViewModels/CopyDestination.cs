using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.ViewModels;

/// <summary>
/// One signed-in account the "Copy to another drive" dialog offers as a destination, with what the
/// dialog's folder browser needs to list it (docs/archive/PLAN-CLOUD-TRANSFER.md T2).
/// </summary>
public sealed record CopyDestination(
    ProviderId Id,
    string DisplayName,
    string RootPath,
    Func<string, CancellationToken, Task<IReadOnlyList<DriveItem>>> ListFolderAsync);
