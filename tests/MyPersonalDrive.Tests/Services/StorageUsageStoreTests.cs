using Microsoft.Data.Sqlite;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using Xunit;

namespace MyPersonalDrive.Tests.Services;

public class StorageUsageStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-usage-{Guid.NewGuid():N}.db");
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Get_ReturnsNull_WhenNothingWasSaved()
    {
        var sut = new StorageUsageStore(_dbPath, "onedrive:default");

        Assert.Null(await sut.GetAsync());
    }

    [Fact]
    public async Task SavedUsage_RoundTrips_WithItsTotalAndTimestamp()
    {
        var sut = new StorageUsageStore(_dbPath, "onedrive:default");

        await sut.SaveAsync(new StorageUsage(720, 1000), Now);

        var stored = await sut.GetAsync();
        Assert.NotNull(stored);
        Assert.Equal(720, stored.Usage.UsedBytes);
        Assert.Equal(1000, stored.Usage.TotalBytes);
        Assert.Equal(Now, stored.FetchedAt);
    }

    [Fact]
    public async Task AMissingTotal_StaysMissing()
    {
        var sut = new StorageUsageStore(_dbPath, "proton:default");

        await sut.SaveAsync(new StorageUsage(5, null), Now);

        Assert.Null((await sut.GetAsync())!.Usage.TotalBytes);
    }

    [Fact]
    public async Task SavingAgain_ReplacesTheRow_AndAccountsDoNotMix()
    {
        var oneDrive = new StorageUsageStore(_dbPath, "onedrive:default");
        var proton = new StorageUsageStore(_dbPath, "proton:default");

        await oneDrive.SaveAsync(new StorageUsage(1, 10), Now);
        await oneDrive.SaveAsync(new StorageUsage(2, 10), Now.AddMinutes(1));
        await proton.SaveAsync(new StorageUsage(99, null), Now);

        Assert.Equal(2, (await oneDrive.GetAsync())!.Usage.UsedBytes);
        Assert.Equal(99, (await proton.GetAsync())!.Usage.UsedBytes);
    }

    [Fact]
    public async Task Clear_ForgetsOnlyThatAccount()
    {
        var oneDrive = new StorageUsageStore(_dbPath, "onedrive:default");
        var proton = new StorageUsageStore(_dbPath, "proton:default");
        await oneDrive.SaveAsync(new StorageUsage(1, 10), Now);
        await proton.SaveAsync(new StorageUsage(2, null), Now);

        await oneDrive.ClearAsync();

        Assert.Null(await oneDrive.GetAsync());
        Assert.NotNull(await proton.GetAsync());
    }
}
