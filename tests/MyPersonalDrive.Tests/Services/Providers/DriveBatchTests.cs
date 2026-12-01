using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers;

/// <summary>The per-file loop that is the default behind <see cref="IDriveOperations.UploadBatchAsync"/> and <see cref="IDriveOperations.DownloadBatchAsync"/>.</summary>
public class DriveBatchTests
{
    [Fact]
    public async Task EachFile_GetsItsOwnResult_AndAFailureDoesNotStopTheRest()
    {
        var attempted = new List<string>();

        var results = await DriveBatch.PerFileAsync(["a", "b", "c", "d"], path =>
        {
            attempted.Add(path);
            return path switch
            {
                "b" => throw new DriveException("upload b", 1, string.Empty, string.Empty, "b is locked", DriveErrorKind.PermissionDenied),
                "c" => throw new FileNotFoundException("c is gone"),
                _ => Task.CompletedTask,
            };
        }, CancellationToken.None);

        Assert.Equal(["a", "b", "c", "d"], attempted);
        Assert.Equal(
            [new FileTransferResult("a"), new FileTransferResult("b", "b is locked"), new FileTransferResult("c", "c is gone"), new FileTransferResult("d")],
            results);
    }

    [Theory]
    [InlineData(DriveErrorKind.NotAuthenticated)]
    [InlineData(DriveErrorKind.Network)]
    [InlineData(DriveErrorKind.Quota)]
    [InlineData(DriveErrorKind.RateLimited)]
    public async Task AFailureThatWouldHitEveryFile_IsThrown_AndStopsTheLoop(DriveErrorKind kind)
    {
        var attempted = new List<string>();

        var ex = await Assert.ThrowsAsync<DriveException>(() => DriveBatch.PerFileAsync(["a", "b"], path =>
        {
            attempted.Add(path);
            throw new DriveException("upload", 1, string.Empty, string.Empty, "nope", kind);
        }, CancellationToken.None));

        Assert.Equal(kind, ex.Kind);
        Assert.Equal(["a"], attempted);
    }
}
