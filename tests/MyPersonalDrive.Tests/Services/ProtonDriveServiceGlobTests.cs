using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services;

/// <summary>
/// How file names survive the CLI, per docs/archive/PLAN-LOCAL-SYNC.md Appendix A #19 (cli-drive 0.9.0):
/// upload reads local paths as globs, and download writes Windows-forbidden characters as <c>_</c>.
/// Found by a real "Copy to another drive" that failed on <c>…[859].docx</c>.
/// </summary>
public sealed class ProtonDriveServiceGlobTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.Glob").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Upload_EscapesBracketsAndWildcards_SoOnlyThatFileMatches()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput(string.Empty);
        var service = new ProtonDriveService(cli);

        await service.UploadFilesAsync(["/stage/casa[859].docx", "/home/u/Docs [old]/w*.txt", "/s/q?.txt", "/s/plain.txt"], "/my-files/D", UploadConflictStrategy.Skip);

        Assert.Equal(
            ["filesystem", "upload", "-f", "skip", "-d", "skip", "/stage/casa[[]859].docx", "/home/u/Docs [[]old]/w[*].txt", "/s/q[?].txt", "/s/plain.txt", "/my-files/D"],
            Assert.Single(cli.Calls).Arguments);
    }

    [Fact]
    public async Task Upload_OfANameTheCliWouldBraceExpand_IsRefused_WithoutCallingIt()
    {
        var cli = new FakeCliExecutor();
        var service = new ProtonDriveService(cli);

        var ex = await Assert.ThrowsAsync<DriveException>(() => service.UploadFilesAsync(["/s/notes {draft,final}.txt"], "/my-files/D"));

        Assert.Equal(DriveErrorKind.InvalidArgument, ex.Kind);
        Assert.Equal(StringKeys.Error.CliBraceExpansion, ex.Detail.Key);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task UploadBatch_FailsOnlyTheBraceExpandingFile_AndSendsTheRestInOneCall()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput("""{"transferredItems":2,"transferredBytes":2,"skippedItems":0,"failedItems":0,"failures":[]}""");
        var service = new ProtonDriveService(cli);

        var results = await service.UploadBatchAsync(["/s/a.txt", "/s/rng{1..2}.txt", "/s/b[1].txt"], "/my-files/D");

        Assert.True(results[0].Succeeded);
        Assert.False(results[1].Succeeded);
        Assert.Equal("/s/rng{1..2}.txt", results[1].Path);
        Assert.True(results[2].Succeeded);
        Assert.Equal(["filesystem", "upload", "--json", "/s/a.txt", "/s/b[[]1].txt", "/my-files/D"], Assert.Single(cli.Calls).Arguments);
    }

    [Theory]
    [InlineData("/s/x {a,b}.txt", true)]
    [InlineData("/s/x {1..2}.txt", true)]
    [InlineData("/s/{a,b}/x.txt", true)]
    [InlineData("/s/x {draft}.txt", false)]
    [InlineData("/s/x {.txt", false)]
    [InlineData("/s/x }a,b{.txt", false)]
    [InlineData("/s/plain.txt", false)]
    public void BraceExpansion_IsRecognisedOnlyWithACommaOrARange(string path, bool expands)
        => Assert.Equal(expands, ProtonDriveService.HasBraceExpansion(path));

    [Fact]
    public void Download_WritesWindowsForbiddenCharactersAsUnderscores()
        => Assert.Equal("star_q_ a_b _ _ _ _ _.txt", ProtonDriveService.NameAsDownloaded("star*q? a:b < > | \" \\.txt"));

    [Fact]
    public async Task Download_PutsTheFileBackUnderItsRealName()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput(args =>
        {
            File.WriteAllText(Path.Combine(args[^1], "q_.txt"), "content");
            return string.Empty;
        });
        var service = new ProtonDriveService(cli);

        await service.DownloadFileAsync("/my-files/D/q?.txt", _folder);

        Assert.Equal("content", File.ReadAllText(Path.Combine(_folder, "q?.txt")));
        Assert.False(File.Exists(Path.Combine(_folder, "q_.txt")));
    }

    [Fact]
    public async Task DownloadBatch_PutsEachFileBackUnderItsRealName()
    {
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput(args =>
        {
            File.WriteAllText(Path.Combine(args[^1], "a_b.txt"), "a");
            File.WriteAllText(Path.Combine(args[^1], "plain.txt"), "p");
            return """{"transferredItems":2,"transferredBytes":2,"skippedItems":0,"failedItems":0,"failures":[]}""";
        });
        var service = new ProtonDriveService(cli);

        var results = await service.DownloadBatchAsync(["/my-files/D/a:b.txt", "/my-files/D/plain.txt"], _folder);

        Assert.All(results, result => Assert.True(result.Succeeded));
        Assert.True(File.Exists(Path.Combine(_folder, "a:b.txt")));
        Assert.True(File.Exists(Path.Combine(_folder, "plain.txt")));
    }

    [Fact]
    public async Task Download_LeavesTheUnderscoreNameAlone_WhenTheRealNameIsAlreadyTaken()
    {
        File.WriteAllText(Path.Combine(_folder, "q?.txt"), "already here");
        var cli = new FakeCliExecutor();
        cli.EnqueueOutput(args =>
        {
            File.WriteAllText(Path.Combine(args[^1], "q_.txt"), "downloaded");
            return string.Empty;
        });
        var service = new ProtonDriveService(cli);

        await service.DownloadFileAsync("/my-files/D/q?.txt", _folder);

        Assert.Equal("already here", File.ReadAllText(Path.Combine(_folder, "q?.txt")));
        Assert.Equal("downloaded", File.ReadAllText(Path.Combine(_folder, "q_.txt")));
    }
}
