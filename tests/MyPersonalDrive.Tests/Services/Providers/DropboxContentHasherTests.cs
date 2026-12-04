using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers;

/// <summary>
/// <see cref="DropboxContentHasher"/> against values that do not come from this code: the empty-file
/// hash, the worked example Dropbox publishes, and expected values computed with Python's
/// <c>hashlib</c> for files at the block boundaries (docs/PLAN-CLOUD-PROVIDERS.md §9.4 vectors a and b).
/// Vector (c), a real upload compared with Dropbox's reply, is a live check (P11.8).
/// </summary>
public class DropboxContentHasherTests : IDisposable
{
    private const int Block = 4 * 1024 * 1024;
    private readonly string _tempFile = Path.GetTempFileName();

    public void Dispose() => File.Delete(_tempFile);

    /// <summary>The bytes the expected values below were computed over: byte i is (i * 31 + 7) mod 256.</summary>
    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        return data;
    }

    private async Task<string> HashOfAsync(byte[] content)
    {
        await File.WriteAllBytesAsync(_tempFile, content);
        return await new DropboxContentHasher().ComputeAsync(_tempFile);
    }

    [Fact]
    public async Task AnEmptyFile_HasNoBlocks_SoItsHashIsSha256OfTheEmptyString()
    {
        // Vector (a): the same value the Dropbox spec uses as its example.
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", await HashOfAsync([]));
    }

    [Fact]
    public void DropboxsPublishedExample_CombinesToItsPublishedContentHash()
    {
        // Vector (b): the 9,711,423-byte Milky Way image on Dropbox's content-hash page. Its three block
        // digests are published, so the combining step is checked without committing the 9.7 MB image.
        var blocks = new[]
        {
            "2a846fa617c3361fc117e1c5c1e1838c336b6a5cef982c1a2d9bdf68f2f1992a",
            "c68469027410ea393eba6551b9fa1e26db775f00eae70a0c3c129a0011a39cf9",
            "7376192de020925ce6c5ef5a8a0405e931b0a9a8c75517aacd9ca24a8a56818b",
        }.Select(Convert.FromHexString);

        Assert.Equal(
            "485291fa0ee50c016982abbfa943957bcd231aae0492ccbaa22c58e3997b35e0",
            DropboxContentHasher.Combine(blocks));
    }

    [Theory]
    [InlineData(1, "b6d58dfa6547c1eb7f0d4ffd3e3bd6452213210ea51baa70b97c31f011187215")]
    [InlineData(Block - 1, "64e7ef76b3905f69503913692cd77845ff944be798a87813d193489c0321f205")]
    [InlineData(Block, "bca3e93b94c12aa6c47bcc903e7083767d74b2e587671c3363a44c2b81264132")]
    [InlineData(Block + 1, "0f58159d5fe331a084fa22edb858ab75855e20634735b15ff70b84a340b5f517")]
    [InlineData(2 * Block, "d0bc5842a04929c1ef07ff0d231fbba3ad8bde4d3f75748f2ea739453517106d")]
    [InlineData(9 * 1024 * 1024 + 123, "fab198582439e4baf5565806dd49872e8842c7c1d6e6f5de1cd54991d6b7ff49")]
    public async Task FilesAroundTheBlockBoundary_MatchTheIndependentlyComputedHash(int length, string expected)
    {
        // Exactly one block, one byte more than a block, exactly two blocks: a block must never be split
        // or followed by an extra empty one. 9 MiB + 123 bytes is the file the live check (c) uploads.
        Assert.Equal(expected, await HashOfAsync(Pattern(length)));
    }

    [Fact]
    public async Task AboveOneBlock_ItIsNotPlainSha256()
    {
        var content = Pattern(Block + 1);
        await File.WriteAllBytesAsync(_tempFile, content);

        var dropbox = await new DropboxContentHasher().ComputeAsync(_tempFile);
        var plain = await new Sha256ContentHasher().ComputeAsync(_tempFile);

        Assert.NotEqual(plain, dropbox);
    }

    [Fact]
    public async Task AFileWithinOneBlock_IsTheHashOfItsHash()
    {
        // One block: SHA-256 of that block's SHA-256 digest. Not the file's plain SHA-256.
        var content = Pattern(1000);
        var expected = DropboxContentHasher.Combine([System.Security.Cryptography.SHA256.HashData(content)]);

        Assert.Equal(expected, await HashOfAsync(content));
    }

    [Fact]
    public async Task TheHash_IsLowercaseHex_OfAFixedLength()
    {
        var hash = await HashOfAsync(Pattern(10));

        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
    }

    [Fact]
    public void Algorithm_IsDropboxContentHash()
        => Assert.Equal(RemoteHashAlgorithm.DropboxContentHash, new DropboxContentHasher().Algorithm);

    [Theory]
    [InlineData(RemoteHashAlgorithm.Sha1, typeof(Sha1ContentHasher))]
    [InlineData(RemoteHashAlgorithm.Sha256, typeof(Sha256ContentHasher))]
    [InlineData(RemoteHashAlgorithm.DropboxContentHash, typeof(DropboxContentHasher))]
    public void ContentHashers_ReturnsTheMatchingHasher(RemoteHashAlgorithm algorithm, Type expected)
        => Assert.IsType(expected, ContentHashers.For(algorithm));

    [Fact]
    public void ContentHashers_HasNothingToComputeFor_None()
        => Assert.Null(ContentHashers.For(RemoteHashAlgorithm.None));

    [Fact]
    public async Task ACancelledToken_StopsTheHash()
    {
        await File.WriteAllBytesAsync(_tempFile, Pattern(100));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DropboxContentHasher().ComputeAsync(_tempFile, cts.Token));
    }
}
