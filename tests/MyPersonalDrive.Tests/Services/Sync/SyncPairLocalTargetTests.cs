using MyPersonalDrive.Services.Sync;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Sync;

public class SyncPairLocalTargetTests
{
    [Theory]
    [InlineData("/my-files/Documentos/Monotributo", "Monotributo")]
    [InlineData("/my-files/Documentos/Monotributo/", "Monotributo")]
    [InlineData(" /my-files/Fotos ", "Fotos")]
    [InlineData("/my-files", "my-files")]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RemoteFolderName_IsTheLastSegment(string? remotePath, string? expected)
    {
        Assert.Equal(expected, SyncPairLocalTarget.RemoteFolderName(remotePath));
    }

    [Fact]
    public void ByDefault_TheRemoteFolderLandsInsideTheChosenOne()
    {
        Assert.True(SyncPairLocalTarget.ShouldCreateSubfolderByDefault("/home/me/Documents/proton-drive", "Monotributo", startedFromLocalFolder: false));
        Assert.Equal("/home/me/Documents/proton-drive/Monotributo",
            SyncPairLocalTarget.Resolve("/home/me/Documents/proton-drive", "Monotributo", createSubfolder: true));
    }

    [Theory]
    [InlineData("/home/me/Documents/Monotributo")]
    [InlineData("/home/me/Documents/Monotributo/")]
    [InlineData("/home/me/Documents/monotributo")]
    public void AFolderThatAlreadyHasTheRemoteName_IsNotNestedAgain(string chosen)
    {
        Assert.False(SyncPairLocalTarget.ShouldCreateSubfolderByDefault(chosen, "Monotributo", startedFromLocalFolder: false));
    }

    [Fact]
    public void StartingFromALocalFolder_SyncsThatExactFolder()
    {
        Assert.False(SyncPairLocalTarget.ShouldCreateSubfolderByDefault("/home/me/Documents/proton-drive", "Monotributo", startedFromLocalFolder: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithNoLocalFolderOrNoRemoteName_ThereIsNothingToNest(string? chosen)
    {
        Assert.False(SyncPairLocalTarget.ShouldCreateSubfolderByDefault(chosen, "Monotributo", startedFromLocalFolder: false));
        Assert.False(SyncPairLocalTarget.ShouldCreateSubfolderByDefault("/home/me/Documents", null, startedFromLocalFolder: false));
    }

    [Fact]
    public void Resolve_WithoutTheSubfolder_IsTheChosenFolderAsIs()
    {
        Assert.Equal("/home/me/Documents/proton-drive",
            SyncPairLocalTarget.Resolve(" /home/me/Documents/proton-drive ", "Monotributo", createSubfolder: false));
        Assert.Equal("/home/me/Documents/proton-drive",
            SyncPairLocalTarget.Resolve("/home/me/Documents/proton-drive", null, createSubfolder: true));
    }
}
