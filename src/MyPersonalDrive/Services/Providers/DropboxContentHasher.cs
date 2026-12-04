using System.Security.Cryptography;
using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers;

/// <summary>
/// Computes a local file's Dropbox <c>content_hash</c>, so it is directly comparable to the one
/// Dropbox reports (docs/PLAN-CLOUD-PROVIDERS.md §9.4): split the file into 4 MiB blocks, SHA-256 each
/// block, concatenate the raw 32-byte digests, SHA-256 that and write it as lowercase hex. A file with
/// no bytes has no blocks, so its hash is the SHA-256 of the empty string.
/// </summary>
/// <remarks>
/// This is not <see cref="Sha256ContentHasher"/>: the two agree only for an empty file, and a
/// mismatch would make every Dropbox file look remotely changed (plan risk R2).
/// </remarks>
public sealed class DropboxContentHasher : IContentHasher
{
    /// <summary>The block size the algorithm is defined over: 4 * 1024 * 1024 bytes.</summary>
    public const int BlockSize = 4 * 1024 * 1024;

    public RemoteHashAlgorithm Algorithm => RemoteHashAlgorithm.DropboxContentHash;

    public async Task<string> ComputeAsync(string localPath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[BlockSize];

        while (true)
        {
            // A single ReadAsync may return fewer bytes than asked for, which would split a block in two.
            var read = await stream.ReadAtLeastAsync(block, BlockSize, throwOnEndOfStream: false, cancellationToken);
            if (read == 0)
            {
                break;
            }

            combined.AppendData(SHA256.HashData(block.AsSpan(0, read)));
            if (read < BlockSize)
            {
                break;
            }
        }

        return Convert.ToHexStringLower(combined.GetHashAndReset());
    }

    /// <summary>The combining step on its own: the hash of the concatenated block digests.</summary>
    internal static string Combine(IEnumerable<byte[]> blockDigests)
    {
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var digest in blockDigests)
        {
            combined.AppendData(digest);
        }

        return Convert.ToHexStringLower(combined.GetHashAndReset());
    }
}
