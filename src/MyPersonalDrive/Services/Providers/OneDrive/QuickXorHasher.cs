using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers.OneDrive;

/// <summary>
/// Computes OneDrive's QuickXorHash, so a local file's hash is directly comparable to the
/// <c>file.hashes.quickXorHash</c> Graph reports (docs/PLAN-CLOUD-PROVIDERS.md §4.4/O4).
///
/// Verified against a real Graph-reported <c>quickXorHash</c> during this phase's
/// live-verification session (docs/PLAN-CLOUD-PROVIDERS.md Appendix A #2): the first attempt
/// (a packed <c>ulong[3]</c> accumulator) matched on 18 of 20 bytes but was wrong at the circular
/// wraparound boundary — see <see cref="QuickXorState"/>'s own doc comment for the specific bug.
/// Confirmed matching Graph's own value on two separate uploads after the fix.
/// </summary>
public sealed class QuickXorHasher : IContentHasher
{
    public RemoteHashAlgorithm Algorithm => RemoteHashAlgorithm.QuickXor;

    public async Task<string> ComputeAsync(string localPath, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        var state = new QuickXorState();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            state.Update(buffer.AsSpan(0, read));
        }

        return Convert.ToBase64String(state.Finish());
    }

    /// <summary>
    /// The algorithm itself, isolated so it can be driven directly by unit tests over in-memory
    /// byte arrays without a temp file.
    ///
    /// The accumulator is a genuinely circular 160-bit (20-byte) buffer — <b>not</b> a 192-bit
    /// (3×ulong) one. An earlier version stored it as <c>ulong[3]</c> and only handled overflow
    /// across a 64-bit element boundary; that missed a byte whose 8 bits cross the *logical*
    /// 160-bit wraparound while sitting inside one 64-bit element (shift position 154: bits
    /// 160–161 must fold back to bit 0). Found against a real Graph-reported
    /// <c>quickXorHash</c> (docs/PLAN-CLOUD-PROVIDERS.md Appendix A #3).
    ///
    /// The fix then XORed one bit at a time, which was correct and slow: 37 MB/s, slower than a
    /// fast connection, measured while checking whether staging was a relay's bottleneck
    /// (docs/archive/PLAN-CLOUD-TRANSFER.md T4). This version keeps what made that one safe — the wrap is
    /// done at the same granularity as the storage — by working in bytes: 160 bits is exactly 20
    /// bytes, so a byte XORed in at bit <c>p</c> touches byte <c>p / 8</c> and, when <c>p</c> isn't
    /// byte-aligned, the next byte <i>modulo 20</i>, and the wrap from bit 159 to bit 0 is simply byte
    /// 19 to byte 0. <c>QuickXorReferenceTests</c> holds the per-bit version as an oracle and checks
    /// this one against it over random lengths and chunk splits.
    /// </summary>
    internal struct QuickXorState
    {
        private const int OutputBytes = 20; // 160-bit digest
        private const int OutputBits = OutputBytes * 8;
        private const int Shift = 11;

        private readonly byte[] _data;
        private long _lengthSoFar;

        /// <summary>
        /// The bit position the next byte goes to: <c>(Shift × index) mod 160</c> for the byte's
        /// 0-based offset in the whole file, advanced by <see cref="Shift"/> per byte rather than
        /// recomputed, and carried across calls so chunk boundaries don't matter.
        /// </summary>
        private int _bitPosition;

        public QuickXorState()
        {
            _data = new byte[OutputBytes];
            _lengthSoFar = 0;
            _bitPosition = 0;
        }

        public void Update(ReadOnlySpan<byte> chunk)
        {
            var data = _data;
            var position = _bitPosition;
            foreach (var value in chunk)
            {
                var index = position >> 3;
                var offset = position & 7;
                data[index] ^= (byte)(value << offset);
                if (offset != 0)
                {
                    // The bits that didn't fit go to the next byte, wrapping 19 → 0.
                    data[index == OutputBytes - 1 ? 0 : index + 1] ^= (byte)(value >> (8 - offset));
                }

                position += Shift;
                if (position >= OutputBits)
                {
                    position -= OutputBits;
                }
            }

            _bitPosition = position;
            _lengthSoFar += chunk.Length;
        }

        public readonly byte[] Finish()
        {
            var result = (byte[])_data.Clone();

            // The total byte count, little-endian, XORed into the last 8 bytes of the digest.
            var lengthBytes = BitConverter.GetBytes(_lengthSoFar);
            for (var i = 0; i < 8; i++)
            {
                result[^(8 - i)] ^= lengthBytes[i];
            }

            return result;
        }
    }
}
