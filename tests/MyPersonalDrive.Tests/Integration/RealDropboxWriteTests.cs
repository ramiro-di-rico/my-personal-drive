using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// P11.8's live checks (docs/PLAN-CLOUD-PROVIDERS.md): the write side of <see cref="DropboxOperations"/> against the
/// real service. **Every write stays inside <c>/MyPersonalDrive-test</c>** (decision of 2026-12-04): the folder is created
/// if it is missing, each run works in its own <c>run-…</c> subfolder, and that subfolder is trashed at the end, whatever
/// the result. Real error bodies and the facts Appendix A3 #8 onward record are logged; file contents are synthetic.
/// </summary>
public sealed class RealDropboxWriteTests : IDisposable
{
    private const string TestRoot = "/MyPersonalDrive-test";
    private const int MiB = 1024 * 1024;
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;
    private readonly string _local = Directory.CreateTempSubdirectory("mypersonaldrive-dropbox-write").FullName;

    public RealDropboxWriteTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_local, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static byte[] Pattern(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        return data;
    }

    private string LocalFile(string name, byte[] content)
    {
        var path = Path.Combine(_local, name);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, Stamped);
        return path;
    }

    private async Task<string> ErrorOf(Func<Task> action, string what)
    {
        try
        {
            await action();
            _output.WriteLine($"{what}: no error");
            return "no error";
        }
        catch (DriveException ex)
        {
            _output.WriteLine($"{what}: {ex.ExitCode} kind={ex.Kind} body={ex.Stderr}");
            return ex.Kind.ToString();
        }
    }

    [DropboxIntegrationFact]
    public async Task TheWriteSide_WorksAgainstTheRealService_InsideTheTestFolder()
    {
        var appKey = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.AppKeyEnvironmentVariable)!;
        var store = new DropboxTokenStore(Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!);
        Assert.True(store.Load() is not null, "No stored token: run RealDropboxAuthTests first (it needs the browser).");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var client = new DropboxHttpClient(new DropboxAuthenticator(appKey, store, http), http);
        var operations = new DropboxOperations(client);

        // ---- the test folder: created if it is missing, and reachable in any case ----
        await ErrorOf(() => operations.CreateFolderAsync("/", "MyPersonalDrive-test"), "create /MyPersonalDrive-test");
        var lower = await operations.ListFolderAsync("/mypersonaldrive-test");
        var exact = await operations.ListFolderAsync(TestRoot);
        _output.WriteLine($"the test folder lists {exact.Count} items, and its lower-case spelling {lower.Count}");
        Assert.Equal(exact.Count, lower.Count);

        var run = $"{TestRoot}/run-{Guid.NewGuid():N}"[..(TestRoot.Length + 13)];
        await operations.CreateFolderAsync(TestRoot, run[(TestRoot.Length + 1)..]);
        try
        {
            await ExerciseAsync(operations, client, run);
        }
        finally
        {
            try
            {
                await operations.TrashItemAsync(run);
                _output.WriteLine("cleanup: the run folder was trashed");
            }
            catch (DriveException ex)
            {
                _output.WriteLine($"cleanup FAILED, remove {run} by hand: {ex.Message}");
            }
        }
    }

    private async Task ExerciseAsync(DropboxOperations operations, DropboxHttpClient client, string run)
    {
        // ---- vector (c): 9 MiB + 123 bytes through an upload session, hash and modified time round-trip ----
        var big = LocalFile("vector-c.bin", Pattern((9 * MiB) + 123));
        await operations.UploadFilesAsync([big], run);
        var uploaded = (await operations.ListFolderAsync(run)).Single(i => i.Name == "vector-c.bin");
        var localHash = await new DropboxContentHasher().ComputeAsync(big);
        _output.WriteLine($"vector (c): local content hash   {localHash}");
        _output.WriteLine($"vector (c): Dropbox content_hash {uploaded.ContentHash}");
        Assert.Equal(localHash, uploaded.ContentHash);
        Assert.Equal("fab198582439e4baf5565806dd49872e8842c7c1d6e6f5de1cd54991d6b7ff49", uploaded.ContentHash);
        Assert.Equal((9 * MiB) + 123, uploaded.Size);
        _output.WriteLine($"client_modified came back as {uploaded.ModifiedAt:O} (sent {new DateTimeOffset(Stamped):O})");
        Assert.Equal(new DateTimeOffset(Stamped), uploaded.ModifiedAt);

        // ---- the same bytes downloaded again have the same hash ----
        var back = Path.Combine(_local, "back");
        await operations.DownloadFileAsync(uploaded.Path, back);
        Assert.Equal(localHash, await new DropboxContentHasher().ComputeAsync(Path.Combine(back, "vector-c.bin")));

        // ---- a small file: single request, modified time, and each conflict strategy ----
        var small = LocalFile("strategies.txt", Pattern(2000));
        await operations.UploadFilesAsync([small], run);
        var first = (await operations.ListFolderAsync(run)).Single(i => i.Name == "strategies.txt");
        Assert.Equal(new DateTimeOffset(Stamped), first.ModifiedAt);

        // Identical content is never a conflict, in any mode (R10): nothing is written.
        var identical = await ErrorOf(() => operations.UploadFilesAsync([small], run, UploadConflictStrategy.None), "upload IDENTICAL content again with None");
        Assert.Equal("no error", identical);

        var changed = LocalFile("strategies.txt", Pattern(3000));
        var none = await ErrorOf(() => operations.UploadFilesAsync([changed], run, UploadConflictStrategy.None), "upload DIFFERENT content over it with None");
        Assert.Equal("AlreadyExists", none);
        await operations.UploadFilesAsync([changed], run, UploadConflictStrategy.Skip);
        var skipped = (await operations.ListFolderAsync(run)).Single(i => i.Name == "strategies.txt");
        _output.WriteLine($"Skip over an existing file with different content: succeeded, the file is still {skipped.Size} bytes");
        Assert.Equal(2000, skipped.Size);

        await operations.UploadFilesAsync([changed], run, UploadConflictStrategy.Replace);
        var replaced = (await operations.ListFolderAsync(run)).Single(i => i.Name == "strategies.txt");
        Assert.Equal(3000, replaced.Size);
        Assert.NotEqual(first.ContentHash, replaced.ContentHash);
        _output.WriteLine($"Replace: same node id after replacing = {first.NodeId == replaced.NodeId}");

        await operations.UploadFilesAsync([changed], run, UploadConflictStrategy.KeepBoth);
        var names = (await operations.ListFolderAsync(run)).Select(i => i.Name).Where(n => n.StartsWith("strategies", StringComparison.Ordinal)).Order().ToList();
        _output.WriteLine($"KeepBoth with identical content left: {string.Join(" | ", names)}");
        var different = LocalFile("strategies.txt", Pattern(4000));
        await operations.UploadFilesAsync([different], run, UploadConflictStrategy.KeepBoth);
        names = (await operations.ListFolderAsync(run)).Select(i => i.Name).Where(n => n.StartsWith("strategies", StringComparison.Ordinal)).Order().ToList();
        _output.WriteLine($"KeepBoth with different content left: {string.Join(" | ", names)}");
        Assert.True(names.Count >= 2, "KeepBoth with different content should add a renamed second file.");

        // ---- a name the header must escape: non-ASCII and a surrogate pair ----
        var odd = "Café ☕ 😀.txt";
        await operations.UploadFilesAsync([LocalFile(odd, Pattern(50))], run);
        var oddItem = (await operations.ListFolderAsync(run)).Single(i => i.Name == odd);
        await operations.DownloadFileAsync(oddItem.Path, Path.Combine(_local, "odd"));
        Assert.Equal(Pattern(50), await File.ReadAllBytesAsync(Path.Combine(_local, "odd", odd)));
        _output.WriteLine("a non-ASCII name with a surrogate pair uploaded, listed and downloaded");

        // ---- real error bodies ----
        await ErrorOf(() => operations.ListFolderAsync($"{run}/does-not-exist"), "list a folder that does not exist");
        await ErrorOf(() => operations.TrashItemAsync($"{run}/does-not-exist.txt"), "trash a file that does not exist");
        await ErrorOf(() => operations.CreateFolderAsync(run, "twice"), "create a folder (first time)");
        var again = await ErrorOf(() => operations.CreateFolderAsync(run, "twice"), "create the same folder again");
        Assert.Equal("AlreadyExists", again);
        await ErrorOf(() => operations.RenameItemAsync($"{run}/missing.txt", "other.txt"), "rename a file that does not exist");
        var intoItself = await ErrorOf(() => operations.MoveItemAsync($"{run}/twice", $"{run}/twice/inside"), "move a folder into itself");
        Assert.Equal("InvalidArgument", intoItself);

        // ---- case-only rename: what Dropbox does with one move, then what the two-step does ----
        await operations.UploadFilesAsync([LocalFile("case.txt", Pattern(10))], run);
        var beforeCase = (await operations.ListFolderAsync(run)).Single(i => i.Name == "case.txt");
        var oneMove = new DropboxRelocationRequest { FromPath = $"{run}/case.txt", ToPath = $"{run}/Case.txt" };
        await ErrorOf(
            async () =>
            {
                using var response = await client.SendAsync("single case-only move_v2", () => DropboxHttpClient.CreateRpc("files/move_v2", oneMove, AppJsonContext.Default.DropboxRelocationRequest));
            },
            "ONE move_v2 for a case-only rename");
        var afterOne = (await operations.ListFolderAsync(run)).Single(i => string.Equals(i.Name, "case.txt", StringComparison.OrdinalIgnoreCase));
        _output.WriteLine($"after the single move the item is named '{afterOne.Name}' (asked for 'Case.txt')");
        await operations.RenameItemAsync($"{run}/{afterOne.Name}", afterOne.Name == "Case.txt" ? "case.txt" : "Case.txt");
        var afterTwo = (await operations.ListFolderAsync(run)).Single(i => string.Equals(i.Name, "case.txt", StringComparison.OrdinalIgnoreCase));
        _output.WriteLine($"after RenameItemAsync the item is named '{afterTwo.Name}'; node id unchanged = {beforeCase.NodeId == afterTwo.NodeId}");
        Assert.NotEqual(afterOne.Name, afterTwo.Name);
        Assert.Equal(beforeCase.NodeId, afterTwo.NodeId);

        // ---- the node id survives a rename and a move (B7) ----
        await operations.UploadFilesAsync([LocalFile("ids.txt", Pattern(20))], run);
        var id0 = (await operations.ListFolderAsync(run)).Single(i => i.Name == "ids.txt").NodeId;
        await operations.RenameItemAsync($"{run}/ids.txt", "ids-renamed.txt");
        var id1 = (await operations.ListFolderAsync(run)).Single(i => i.Name == "ids-renamed.txt").NodeId;
        await operations.MoveItemAsync($"{run}/ids-renamed.txt", $"{run}/twice");
        var id2 = (await operations.ListFolderAsync($"{run}/twice")).Single(i => i.Name == "ids-renamed.txt").NodeId;
        _output.WriteLine($"node id stable across rename = {id0 == id1}, across move = {id1 == id2}");
        Assert.Equal(id0, id1);
        Assert.Equal(id1, id2);

        // ---- copy, then trash ----
        await operations.CopyItemAsync($"{run}/twice/ids-renamed.txt", run, "copied.txt");
        Assert.Contains(await operations.ListFolderAsync(run), i => i.Name == "copied.txt");
        var copiedId = (await operations.ListFolderAsync(run)).Single(i => i.Name == "copied.txt").NodeId;
        _output.WriteLine($"a copy has its own node id = {copiedId != id2}");
        await operations.TrashItemAsync($"{run}/copied.txt");
        Assert.DoesNotContain(await operations.ListFolderAsync(run), i => i.Name == "copied.txt");

        // ---- a share link, twice ----
        var link = await operations.CreateShareLinkAsync($"{run}/strategies.txt");
        var again2 = await operations.CreateShareLinkAsync($"{run}/strategies.txt");
        _output.WriteLine($"share link starts with https://www.dropbox.com/: {link.StartsWith("https://www.dropbox.com/", StringComparison.Ordinal)}; the second call returned the same link: {link == again2}");
        Assert.StartsWith("https://", link);
        Assert.Equal(link, again2);

        // The raw error Dropbox sends when a link already exists, which CreateShareLinkAsync reads the url out of.
        var arg = new DropboxPathRequest { Path = $"{run}/strategies.txt" };
        await ErrorOf(
            async () =>
            {
                using var response = await client.SendAsync("create_shared_link_with_settings again", () => DropboxHttpClient.CreateRpc("sharing/create_shared_link_with_settings", arg, AppJsonContext.Default.DropboxPathRequest));
            },
            "create a shared link that already exists");
    }
}
