namespace MyPersonalDrive.Models;

/// <summary>
/// Which algorithm produced a <see cref="NodeFingerprint.ContentHash"/> or a provider's
/// <c>Capabilities.RemoteHash</c>. Lives in <c>Models</c> rather than <c>Services.Providers</c>
/// because <see cref="NodeFingerprint"/> — a plain data record — needs it too; see
/// docs/PLAN-CLOUD-PROVIDERS.md §2.5/§3 (P3).
/// </summary>
public enum RemoteHashAlgorithm
{
    None,
    Sha1,
    Sha256,
    QuickXor,

    /// <summary>
    /// Dropbox's <c>content_hash</c>: SHA-256 over the concatenated SHA-256 digests of 4 MiB blocks
    /// (docs/PLAN-CLOUD-PROVIDERS.md §9.4). Not plain SHA-256 for any file over 4 MiB. Appended last:
    /// <c>SyncStateStore</c> persists these by name, so the existing members must not move.
    /// </summary>
    DropboxContentHash
}
