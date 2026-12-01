using MyPersonalDrive.Services.Providers.OneDrive;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.OneDrive;

/// <summary>
/// <see cref="QuickXorHasher"/>'s byte-wise accumulator against the per-bit version it replaced,
/// kept here as an oracle. The per-bit one is slow but has nowhere for a boundary case to hide; it
/// is the version that was first confirmed against Graph's real hash (docs/PLAN-CLOUD-PROVIDERS.md
/// Appendix A #3). Lengths cover the 160-byte cycle of bit positions several times over, so every
/// position, aligned and not, and the wrap from bit 159 to bit 0 are all exercised.
/// </summary>
public class QuickXorReferenceTests
{
    [Fact]
    public void TheFastAccumulator_MatchesThePerBitOne_ForEveryLengthAndChunking()
    {
        var random = new Random(20261201);
        for (var length = 0; length <= 1000; length++)
        {
            var data = new byte[length];
            random.NextBytes(data);

            var fast = new QuickXorHasher.QuickXorState();
            var offset = 0;
            while (offset < length)
            {
                var take = Math.Min(length - offset, random.Next(1, 200));
                fast.Update(data.AsSpan(offset, take));
                offset += take;
            }

            Assert.True(PerBit(data).AsSpan().SequenceEqual(fast.Finish()), $"Differs from the per-bit reference at length {length}.");
        }
    }

    [Fact]
    public void AllOnes_MatchesThePerBitOne()
    {
        // Every bit set, so every carry into the next byte and across the wrap is non-zero.
        var data = Enumerable.Repeat((byte)0xFF, 3 * 160 + 7).ToArray();
        var fast = new QuickXorHasher.QuickXorState();
        fast.Update(data);

        Assert.Equal(PerBit(data), fast.Finish());
    }

    /// <summary>The per-bit algorithm, as it shipped until 2026-12-01.</summary>
    private static byte[] PerBit(byte[] content)
    {
        const int outputBits = 160;
        const int shift = 11;
        var accumulator = new byte[outputBits / 8];
        for (long i = 0; i < content.Length; i++)
        {
            var bitPosition = (int)(shift * (i % outputBits)) % outputBits;
            for (var bit = 0; bit < 8; bit++)
            {
                if ((content[i] & (1 << bit)) == 0)
                {
                    continue;
                }

                var target = (bitPosition + bit) % outputBits;
                accumulator[target / 8] ^= (byte)(1 << (target % 8));
            }
        }

        var lengthBytes = BitConverter.GetBytes((long)content.Length);
        for (var i = 0; i < 8; i++)
        {
            accumulator[^(8 - i)] ^= lengthBytes[i];
        }

        return accumulator;
    }
}
