using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Services.Sync;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// L2's engine-level rehearsal (docs/PLAN-CLOUD-PROVIDERS.md P11.11): the real sync engine, wired the way the app wires it
/// (Dropbox's hasher and hash tag), against a real Dropbox folder, through a full two-way lifecycle: a file each way, an edit on
/// each side, a rename on each side, a delete on each side, and a repeated cycle after each change to catch the
/// repeating upload of R10. **Everything stays inside <c>/MyPersonalDrive-test</c>**, in a throwaway <c>sync-…</c> folder that is
/// trashed at the end. It does not replace L2, which is the user running the real app on a real folder; it makes sure the
/// engine itself is sound before asking for that time.
/// </summary>
public sealed class RealDropboxSyncTests : IDisposable
{
    private const string TestRoot = "/MyPersonalDrive-test";

    private readonly ITestOutputHelper _output;
    private readonly string _localRoot = Directory.CreateTempSubdirectory("mypersonaldrive-dropbox-sync").FullName;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-dropbox-sync-{Guid.NewGuid():N}.db");
    private readonly string _remoteName = $"sync-{Guid.NewGuid():N}"[..13];
    private int _uploads;
    private int _downloads;

    public RealDropboxSyncTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private string RemoteRoot => $"{TestRoot}/{_remoteName}";

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_localRoot, recursive: true);
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    private void WriteSettled(string relative, string content, int minutesAgo = 5)
    {
        var path = Path.Combine(_localRoot, relative);
        File.WriteAllText(path, content);
        // Backdated so the scanner's "still being written" guard does not skip it this cycle.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
    }

    private string Describe(SyncPlan plan) => string.Join(", ", plan.Actions.Select(a => $"{a.Operation} {a.RelativePath}"));

    [DropboxIntegrationFact]
    public async Task TwoWay_FullLifecycle_AgainstTheRealAccount()
    {
        var appKey = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.AppKeyEnvironmentVariable)!;
        var store = new DropboxTokenStore(Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!);
        Assert.True(store.Load() is not null, "No stored token: run RealDropboxAuthTests first (it needs the browser).");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var authenticator = new DropboxAuthenticator(appKey, store, http);
        var provider = new DropboxProvider(authenticator, new DropboxHttpClient(authenticator, http));
        provider.Activity += (_, a) =>
        {
            if (a.Kind != ActivityKind.Started || a.Label is null)
            {
                return;
            }

            if (a.Label.Contains("files/upload", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _uploads);
            }

            if (a.Label.Contains("files/download", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _downloads);
            }
        };
        var operations = provider.Operations;

        // The way the app composes it (App.axaml.cs): the hasher and the hash tag come from the provider's capabilities.
        var stateStore = new SyncStateStore(_dbPath);
        var sut = new SyncExecutor(
            operations, stateStore, new LocalScanner(), new RemoteScanner(provider),
            hasher: ContentHashers.For(provider.Capabilities.RemoteHash), remoteHashAlgorithm: provider.Capabilities.RemoteHash);

        try
        {
            await operations.CreateFolderAsync(TestRoot, _remoteName);

            // ---------- arrange: a remote-only file, a local-only file, and a local-only folder
            var seed = Path.Combine(_localRoot, "remote-only.txt");
            await File.WriteAllTextAsync(seed, "came from the cloud");
            await operations.UploadFilesAsync([seed], RemoteRoot);
            File.Delete(seed);
            WriteSettled("local-only.txt", "came from this machine");
            Directory.CreateDirectory(Path.Combine(_localRoot, "local-folder"));

            var pair = await stateStore.CreatePairAsync(RemoteRoot, _localRoot, SyncDirection.TwoWay, ConflictPolicy.KeepBoth);

            // ---------- run 1: one file each way, and a folder created remotely
            var first = await sut.RunAsync(pair);
            _output.WriteLine($"run 1: {Describe(first)}");
            Assert.Equal(1, first.Stats.FilesToDownload);
            Assert.Equal(1, first.Stats.FilesToUpload);
            Assert.Equal(1, first.Stats.FoldersToCreateRemotely);
            Assert.Equal("came from the cloud", await File.ReadAllTextAsync(Path.Combine(_localRoot, "remote-only.txt")));
            var remote = await ListAsync(operations);
            Assert.Contains("local-only.txt", remote.Keys);
            Assert.True(remote["local-folder"].IsFolder);

            // The uploaded file's remote mtime equals the local one, which is what keeps the baseline stable (R10).
            var localMtime = File.GetLastWriteTimeUtc(Path.Combine(_localRoot, "local-only.txt"));
            Assert.Equal(localMtime, remote["local-only.txt"].ModifiedAt!.Value.UtcDateTime, TimeSpan.FromSeconds(2));

            // ---------- two cycles with nothing changed: the check for a repeating upload (R10)
            var uploadsBefore = _uploads;
            var second = await sut.RunAsync(pair);
            var third = await sut.RunAsync(pair);
            _output.WriteLine($"run 2: {second.Actions.Count} action(s); run 3: {third.Actions.Count} action(s); uploads in between: {_uploads - uploadsBefore}");
            Assert.Empty(second.Actions);
            Assert.Empty(third.Actions);
            Assert.Equal(uploadsBefore, _uploads);

            // ---------- a local edit is uploaded over the remote copy, once, and settles
            WriteSettled("local-only.txt", "edited on this machine, definitely longer than before");
            var edit = await sut.RunAsync(pair);
            _output.WriteLine($"local edit: {Describe(edit)}");
            Assert.Equal(1, edit.Stats.FilesToUpload);
            var afterEdit = await ListAsync(operations);
            Assert.Single(afterEdit.Keys.Where(k => k.StartsWith("local-only", StringComparison.Ordinal)));
            Assert.Equal("edited on this machine, definitely longer than before".Length, afterEdit["local-only.txt"].Size);
            Assert.Empty((await sut.RunAsync(pair)).Actions);
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- a remote edit comes down (staged outside the synced folder, so the engine never sees it)
            var staging = Directory.CreateTempSubdirectory("mypersonaldrive-dropbox-stage").FullName;
            var staged = Path.Combine(staging, "remote-only.txt");
            await File.WriteAllTextAsync(staged, "edited in the cloud, and longer than the first version");
            File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddMinutes(-1));
            await operations.UploadFilesAsync([staged], RemoteRoot, UploadConflictStrategy.Replace);
            Directory.Delete(staging, recursive: true);
            var remoteEditRun = await sut.RunAsync(pair);
            _output.WriteLine($"remote edit: {Describe(remoteEditRun)}");
            Assert.Equal(1, remoteEditRun.Stats.FilesToDownload);
            Assert.Equal("edited in the cloud, and longer than the first version", await File.ReadAllTextAsync(Path.Combine(_localRoot, "remote-only.txt")));
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- a remote rename moves the local file and transfers nothing
            await operations.RenameItemAsync($"{RemoteRoot}/local-only.txt", "renamed-remotely.txt");
            var downloadsBefore = _downloads;
            var renameRun = await sut.RunAsync(pair);
            _output.WriteLine($"remote rename: {Describe(renameRun)}");
            Assert.Equal(1, renameRun.Stats.FilesToMoveLocally);
            Assert.Equal(0, renameRun.Stats.FilesToDownload);
            Assert.Equal(downloadsBefore, _downloads);
            Assert.True(File.Exists(Path.Combine(_localRoot, "renamed-remotely.txt")));
            Assert.False(File.Exists(Path.Combine(_localRoot, "local-only.txt")));
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- a local rename moves the remote file and transfers nothing
            File.Move(Path.Combine(_localRoot, "renamed-remotely.txt"), Path.Combine(_localRoot, "renamed-locally.txt"));
            File.SetLastWriteTimeUtc(Path.Combine(_localRoot, "renamed-locally.txt"), DateTime.UtcNow.AddMinutes(-5));
            var uploadsBeforeRename = _uploads;
            var localRename = await sut.RunAsync(pair);
            _output.WriteLine($"local rename: {Describe(localRename)}");
            Assert.Equal(1, localRename.Stats.FilesToMoveRemotely);
            Assert.Equal(0, localRename.Stats.FilesToUpload);
            Assert.Equal(uploadsBeforeRename, _uploads);
            var afterRename = await ListAsync(operations);
            Assert.Contains("renamed-locally.txt", afterRename.Keys);
            Assert.DoesNotContain("renamed-remotely.txt", afterRename.Keys);
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- a local delete trashes the remote copy; nothing is resurrected
            File.Delete(Path.Combine(_localRoot, "remote-only.txt"));
            var localDelete = await sut.RunAsync(pair);
            _output.WriteLine($"local delete: {Describe(localDelete)}");
            Assert.Equal(1, localDelete.Stats.ToTrashRemote);
            Assert.Empty((await sut.RunAsync(pair)).Actions);
            Assert.False(File.Exists(Path.Combine(_localRoot, "remote-only.txt")), "the deleted file was resurrected");
            Assert.DoesNotContain("remote-only.txt", (await ListAsync(operations)).Keys);

            // ---------- a remote delete removes the local copy
            await operations.TrashItemAsync($"{RemoteRoot}/renamed-locally.txt");
            var remoteDelete = await sut.RunAsync(pair);
            _output.WriteLine($"remote delete: {Describe(remoteDelete)}");
            Assert.Equal(1, remoteDelete.Stats.ToDeleteLocal);
            Assert.False(File.Exists(Path.Combine(_localRoot, "renamed-locally.txt")));
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- a file over the session threshold, both ways, and then quiet
            var bigName = "big.bin";
            var bigBytes = new byte[(9 * 1024 * 1024) + 123];
            for (var i = 0; i < bigBytes.Length; i++)
            {
                bigBytes[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            var bigPath = Path.Combine(_localRoot, bigName);
            await File.WriteAllBytesAsync(bigPath, bigBytes);
            File.SetLastWriteTimeUtc(bigPath, DateTime.UtcNow.AddMinutes(-5));
            var big = await sut.RunAsync(pair);
            _output.WriteLine($"big file: {Describe(big)}");
            Assert.Equal(1, big.Stats.FilesToUpload);
            var remoteBig = (await ListAsync(operations))[bigName];
            Assert.Equal("fab198582439e4baf5565806dd49872e8842c7c1d6e6f5de1cd54991d6b7ff49", remoteBig.ContentHash);
            Assert.Empty((await sut.RunAsync(pair)).Actions);
            Assert.Empty((await sut.RunAsync(pair)).Actions);

            // ---------- the pair ends healthy, with a baseline that carries Dropbox's hash tag
            var finalPair = await stateStore.GetPairAsync(pair.Id);
            Assert.Equal(SyncPairStatus.Ok, finalPair!.LastStatus);
            Assert.Null(finalPair.LastError);
            var baseline = await stateStore.GetBaselineAsync(pair.Id);
            _output.WriteLine($"baseline entries: {string.Join(", ", baseline.Keys.Order())}");
            Assert.Equal(["big.bin", "local-folder"], baseline.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal(RemoteHashAlgorithm.DropboxContentHash, baseline["big.bin"].RemoteAtSync!.HashAlgorithm);
            Assert.Equal(RemoteHashAlgorithm.DropboxContentHash, baseline["big.bin"].LocalAtSync!.HashAlgorithm);
            Assert.NotNull(baseline["big.bin"].RemoteAtSync!.NodeId);
            _output.WriteLine($"uploads={_uploads} downloads={_downloads} over the whole run");
        }
        finally
        {
            try
            {
                await operations.TrashItemAsync(RemoteRoot);
                _output.WriteLine("cleanup: the sync folder was trashed");
            }
            catch (DriveException ex)
            {
                _output.WriteLine($"cleanup FAILED, remove {RemoteRoot} by hand: {ex.Message}");
            }
        }
    }

    private async Task<Dictionary<string, DriveItem>> ListAsync(IDriveOperations operations)
        => (await operations.ListFolderAsync(RemoteRoot)).ToDictionary(item => item.Name, item => item);
}
