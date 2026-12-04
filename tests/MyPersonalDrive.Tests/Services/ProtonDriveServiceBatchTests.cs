using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services;

/// <summary>
/// <see cref="ProtonDriveService.UploadBatchAsync"/>/<see cref="ProtonDriveService.DownloadBatchAsync"/>
/// against the outcomes captured from cli-drive 0.9.0 in docs/archive/PLAN-LOCAL-SYNC.md Appendix A #18:
/// a `--json` summary naming per-file failures, and a call that stops before transferring anything
/// when one path doesn't resolve.
/// </summary>
public class ProtonDriveServiceBatchTests
{
    private const string AllTransferred = """{"transferredItems":2,"transferredBytes":14,"skippedItems":0,"failedItems":0,"failures":[]}""";

    /// <summary>As <c>ProtonDriveCliExecutor</c> builds it: the message is stderr, unless stderr is only the `=====` crash banner, then stdout.</summary>
    private static DriveException CliFailure(string stdout, string stderr, DriveErrorKind kind)
        => new("filesystem upload", 1, stdout, stderr, stderr.Trim().Trim('=').Trim().Length > 0 ? stderr : stdout, kind);

    [Fact]
    public async Task UploadBatchAsync_SendsOneCall_WithJsonAfterTheSubcommand_AndReportsEveryFile()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput(AllTransferred);
        var service = new ProtonDriveService(cli);

        var results = await service.UploadBatchAsync(["/stage/a.txt", "/stage/b.txt"], "/my-files/Docs", UploadConflictStrategy.Replace);

        Assert.Equal([new FileTransferResult("/stage/a.txt"), new FileTransferResult("/stage/b.txt")], results);
        var call = Assert.Single(cli.Calls);
        Assert.Equal(["filesystem", "upload", "--json", "-f", "replace", "-d", "replace", "/stage/a.txt", "/stage/b.txt", "/my-files/Docs"], call.Arguments);
    }

    [Fact]
    public async Task UploadBatchAsync_AFileThatFailsDuringTransfer_IsReportedByName_AndTheRestSucceed()
    {
        var cli = new FakeCliExecutor();
        // Verbatim shape from Appendix A #18 (paths shortened).
        cli.EnqueueFailure(CliFailure(
            """{"transferredItems":1,"transferredBytes":7,"skippedItems":0,"failedItems":1,"failures":[{"name":"locked.txt","error":"Error: EACCES: permission denied, open '/stage/locked.txt'"}]}""",
            "1 item(s) failed to upload",
            DriveErrorKind.PermissionDenied));
        var service = new ProtonDriveService(cli);

        var results = await service.UploadBatchAsync(["/stage/d.txt", "/stage/locked.txt"], "/my-files/Docs", UploadConflictStrategy.Replace);

        Assert.True(results[0].Succeeded);
        Assert.Equal("Error: EACCES: permission denied, open '/stage/locked.txt'", results[1].Error);
        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task UploadBatchAsync_ACallThatStopsBeforeTransferring_IsRetriedOneFilePerCall()
    {
        var cli = new FakeCliExecutor();
        // A missing local file aborts the whole call: zeros in the summary, then the crash dump.
        cli.EnqueueFailure(CliFailure(
            "{\"transferredItems\":0,\"transferredBytes\":0,\"skippedItems\":0,\"failedItems\":0,\"failures\":[]}\nENOENT: no such file or directory, lstat '/stage/missing.txt'",
            "===============================================",
            DriveErrorKind.NotFound));
        cli.EnqueueOutput(string.Empty);
        cli.EnqueueFailure(CliFailure("ENOENT: no such file or directory, lstat '/stage/missing.txt'", "=====", DriveErrorKind.NotFound));
        cli.EnqueueOutput(string.Empty);
        var service = new ProtonDriveService(cli);

        var results = await service.UploadBatchAsync(["/stage/a.txt", "/stage/missing.txt", "/stage/b.txt"], "/my-files/Docs", UploadConflictStrategy.Skip);

        Assert.True(results[0].Succeeded);
        Assert.Contains("ENOENT", results[1].Error);
        Assert.True(results[2].Succeeded);
        Assert.Equal(4, cli.Calls.Count);
        Assert.All(cli.Calls.Skip(1), call => Assert.DoesNotContain("--json", call.Arguments));
        Assert.Equal(["filesystem", "upload", "-f", "skip", "-d", "skip", "/stage/missing.txt", "/my-files/Docs"], cli.Calls[2].Arguments);
    }

    [Fact]
    public async Task UploadBatchAsync_AFailureThatWouldHitEveryFile_IsThrown_WithoutRetrying()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueFailure(CliFailure(string.Empty, "Please login first", DriveErrorKind.NotAuthenticated));
        var service = new ProtonDriveService(cli);

        var ex = await Assert.ThrowsAsync<DriveException>(() => service.UploadBatchAsync(["/stage/a.txt", "/stage/b.txt"], "/my-files/Docs"));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task UploadBatchAsync_AFailureNamingNoInput_IsResolvedByRetryingEachFile()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueFailure(CliFailure(
            """{"transferredItems":0,"transferredBytes":0,"skippedItems":0,"failedItems":1,"failures":[{"name":"something-else","error":"Error: boom"}]}""",
            "1 item(s) failed to upload",
            DriveErrorKind.Unknown));
        cli.EnqueueOutput(string.Empty);
        var service = new ProtonDriveService(cli);

        var results = await service.UploadBatchAsync(["/stage/a.txt"], "/my-files/Docs");

        Assert.True(Assert.Single(results).Succeeded);
        Assert.Equal(2, cli.Calls.Count);
    }

    [Fact]
    public async Task DownloadBatchAsync_MatchesAFailureByNodeName_WithTheSlashEscapeUndone()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueFailure(CliFailure(
            """{"transferredItems":1,"transferredBytes":5,"skippedItems":0,"failedItems":1,"failures":[{"name":"in/voice","error":"Error: download failed"}]}""",
            "1 item(s) failed to download",
            DriveErrorKind.Unknown));
        var service = new ProtonDriveService(cli);

        var results = await service.DownloadBatchAsync(["/my-files/Docs/a.txt", "/my-files/Docs/in\\/voice"], "/stage");

        Assert.True(results[0].Succeeded);
        Assert.Equal("Error: download failed", results[1].Error);
        Assert.Equal(["filesystem", "download", "--json", "/my-files/Docs/a.txt", "/my-files/Docs/in\\/voice", "/stage"], Assert.Single(cli.Calls).Arguments);
    }

    [Fact]
    public async Task DownloadBatchAsync_ANodeThatDoesNotExist_IsRetriedOneFilePerCall()
    {
        var cli = new FakeCliExecutor();
        // Appendix A #18: exit 1, nothing downloaded, "Node not found: nope.txt" on stderr.
        cli.EnqueueFailure(CliFailure(
            """{"transferredItems":0,"transferredBytes":0,"skippedItems":0,"failedItems":0,"failures":[]}""",
            "Node not found: nope.txt",
            DriveErrorKind.NotFound));
        cli.EnqueueOutput(string.Empty);
        cli.EnqueueFailure(CliFailure(string.Empty, "Node not found: nope.txt", DriveErrorKind.NotFound));
        var service = new ProtonDriveService(cli);

        var results = await service.DownloadBatchAsync(["/my-files/Docs/d.txt", "/my-files/Docs/nope.txt"], "/stage");

        Assert.True(results[0].Succeeded);
        Assert.Equal("Node not found: nope.txt", results[1].Error);
        Assert.Equal(["filesystem", "download", "/my-files/Docs/nope.txt", "/stage"], cli.Calls[2].Arguments);
    }
}
