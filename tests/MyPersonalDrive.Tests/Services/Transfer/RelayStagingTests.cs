using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Transfer;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Transfer;

public sealed class RelayStagingTests : IDisposable
{
    private readonly string _appFolder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.RelayStaging").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_appFolder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void EachBatch_GetsAFolderOfItsOwn_UnderTheAppFolder()
    {
        var staging = new RelayStaging(_appFolder);

        var first = staging.CreateBatchFolder();
        var second = staging.CreateBatchFolder();

        Assert.NotEqual(first, second);
        Assert.StartsWith(Path.Combine(_appFolder, RelayStaging.FolderName), first);
        Assert.True(Directory.Exists(first));
    }

    [Fact]
    public void CleanUpLeftovers_RemovesEverythingACrashedRunLeftBehind()
    {
        var staging = new RelayStaging(_appFolder);
        var batch = staging.CreateBatchFolder();
        File.WriteAllText(Path.Combine(batch, "half.bin"), "partial");
        File.WriteAllText(Path.Combine(staging.Root, "stray.tmp"), "x");

        Assert.Equal(2, staging.CleanUpLeftovers());
        Assert.Empty(Directory.EnumerateFileSystemEntries(staging.Root));
    }

    [Fact]
    public void CleanUpLeftovers_WithNoStagingFolderYet_DoesNothing()
        => Assert.Equal(0, new RelayStaging(_appFolder).CleanUpLeftovers());

    [Fact]
    public void EnsureSpaceFor_RefusesWhenTheVolumeIsTooFull()
    {
        var staging = new RelayStaging(_appFolder, _ => 100);

        var ex = Assert.Throws<LocalizedIOException>(() => staging.EnsureSpaceFor(1000));

        Assert.Equal(StringKeys.Error.RelayNotEnoughSpace, ex.Detail.Key);
    }

    [Fact]
    public void EnsureSpaceFor_AnUnknownFreeSpaceFigure_DoesNotBlock()
        => new RelayStaging(_appFolder, _ => null).EnsureSpaceFor(long.MaxValue);
}
