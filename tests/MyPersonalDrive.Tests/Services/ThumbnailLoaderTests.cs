using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using Xunit;

namespace MyPersonalDrive.Tests.Services;

/// <summary>
/// docs/archive/PLAN-THUMBNAILS.md §2. What matters: a thumbnail is fetched once per version of the image,
/// "no thumbnail" is remembered but a transient failure is not, no failure escapes as an
/// exception, and the provider never sees more requests at once than its concurrency allows.
/// </summary>
public class ThumbnailLoaderTests
{
    private static readonly DateTimeOffset January = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static DriveItem Image(string name = "photo.jpg", DateTimeOffset? modified = null, string? id = "id-1")
        => new($"/{name}", name, IsFolder: false, Size: 1000, ModifiedAt: modified ?? January, NodeId: id);

    [Fact]
    public async Task ASecondLoadOfTheSameImage_IsServedFromMemory()
    {
        var source = new FakeThumbnailSource { Respond = _ => [1, 2, 3] };
        var sut = new ThumbnailLoader(source, maxConcurrency: 2);

        var first = await sut.LoadAsync(Image());
        var second = await sut.LoadAsync(Image());

        Assert.Equal(new byte[] { 1, 2, 3 }, first);
        Assert.Same(first, second);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task AnEditedImage_IsFetchedAgain()
    {
        var source = new FakeThumbnailSource { Respond = _ => [1] };
        var sut = new ThumbnailLoader(source, maxConcurrency: 2);

        await sut.LoadAsync(Image());
        await sut.LoadAsync(Image(modified: January.AddDays(1)));

        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task NoThumbnail_IsRemembered()
    {
        var source = new FakeThumbnailSource { Respond = _ => null };
        var sut = new ThumbnailLoader(source, maxConcurrency: 2);

        Assert.Null(await sut.LoadAsync(Image()));
        Assert.Null(await sut.LoadAsync(Image()));
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task AProviderFailure_ReadsAsNoThumbnail_AndIsTriedAgainNextTime()
    {
        var source = new FakeThumbnailSource
        {
            Respond = _ => throw new DriveException("GET thumbnail", 503, string.Empty, string.Empty, "throttled", DriveErrorKind.Network),
        };
        var sut = new ThumbnailLoader(source, maxConcurrency: 2);

        Assert.Null(await sut.LoadAsync(Image()));
        Assert.Null(await sut.LoadAsync(Image()));
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task Cancellation_StillEscapes()
    {
        var sut = new ThumbnailLoader(new FakeThumbnailSource { Respond = _ => [1] }, maxConcurrency: 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.LoadAsync(Image(), cts.Token));
    }

    [Fact]
    public async Task TheOldestThumbnail_IsEvictedPastCapacity()
    {
        var source = new FakeThumbnailSource { Respond = _ => [1] };
        var sut = new ThumbnailLoader(source, maxConcurrency: 1, capacity: 2);

        await sut.LoadAsync(Image("a.jpg", id: "a"));
        await sut.LoadAsync(Image("b.jpg", id: "b"));
        await sut.LoadAsync(Image("c.jpg", id: "c"));
        await sut.LoadAsync(Image("a.jpg", id: "a"));

        Assert.Equal(4, source.Calls);
    }

    [Fact]
    public async Task NeverMoreRequestsInFlight_ThanTheConcurrencyAllows()
    {
        var source = new FakeThumbnailSource { Respond = _ => [1], Delay = TimeSpan.FromMilliseconds(20) };
        var sut = new ThumbnailLoader(source, maxConcurrency: 2);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => sut.LoadAsync(Image($"{i}.jpg", id: $"id-{i}"))));

        Assert.Equal(8, source.Calls);
        Assert.Equal(2, source.MaxInFlight);
    }

    [Theory]
    [InlineData("photo.jpg", false, false, true)]
    [InlineData("photo.PNG", false, false, true)]
    [InlineData("clip.mp4", false, false, false)]
    [InlineData("Pictures", true, false, false)]
    [InlineData("photo.jpg", false, true, false)]
    public void CanHaveThumbnail_OnlyForImageFilesWithContent(string name, bool isFolder, bool remoteOnly, bool expected)
        => Assert.Equal(expected, ThumbnailLoader.CanHaveThumbnail(new DriveItem($"/{name}", name, isFolder, IsRemoteOnlyDocument: remoteOnly)));

    private sealed class FakeThumbnailSource : IThumbnailSource
    {
        private int _inFlight;

        public Func<DriveItem, byte[]?> Respond { get; init; } = _ => null;

        public TimeSpan Delay { get; init; }

        public int Calls;

        public int MaxInFlight;

        public async Task<byte[]?> GetThumbnailAsync(DriveItem item, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref MaxInFlight, now);
            try
            {
                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }

                return Respond(item);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }
}
