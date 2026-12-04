using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// Optional capability: a small preview image the backend generated itself. Present on
/// <see cref="ICloudDriveProvider.Thumbnails"/> only where it costs one cheap request — OneDrive
/// (Graph <c>thumbnails</c>) and Google Drive (<c>thumbnailLink</c>). Proton leaves this null: its
/// CLI has no such endpoint, and downloading every image instead is the cost
/// docs/archive/PLAN-THUMBNAILS.md §4 decided against.
/// </summary>
public interface IThumbnailSource
{
    /// <summary>
    /// The width a thumbnail is asked for and decoded at: a gallery tile's ~200 px of usable width
    /// (docs/archive/PLAN-THUMBNAILS.md §3), with room for a high-DPI screen.
    /// </summary>
    const int PreferredPixels = 512;

    /// <summary>The encoded image, or null when the backend has no thumbnail for <paramref name="item"/>.</summary>
    Task<byte[]?> GetThumbnailAsync(DriveItem item, CancellationToken cancellationToken = default);
}
