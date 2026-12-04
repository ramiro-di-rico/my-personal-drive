using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers.OneDrive;

namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// The one mapping from a <see cref="RemoteHashAlgorithm"/> to the hasher that computes it locally,
/// so a local hash and a provider's reported one are directly comparable
/// (docs/PLAN-CLOUD-PROVIDERS.md P3). A real switch, not a two-way <c>? :</c>: falling through to
/// SHA-1 for an algorithm added later is exactly the R2 bug that made every Google Drive file look
/// remotely changed.
/// </summary>
public static class ContentHashers
{
    /// <summary>Null for <see cref="RemoteHashAlgorithm.None"/>: there is nothing to compute it against.</summary>
    public static IContentHasher? For(RemoteHashAlgorithm algorithm) => algorithm switch
    {
        RemoteHashAlgorithm.Sha1 => new Sha1ContentHasher(),
        RemoteHashAlgorithm.Sha256 => new Sha256ContentHasher(),
        RemoteHashAlgorithm.QuickXor => new QuickXorHasher(),
        RemoteHashAlgorithm.DropboxContentHash => new DropboxContentHasher(),
        _ => null,
    };
}
