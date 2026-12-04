using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.OneDrive;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Transfer;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// Needs both a signed-in Proton CLI (<see cref="IntegrationFactAttribute"/>) and a signed-in OneDrive
/// token store (<see cref="RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable"/> plus
/// <see cref="OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable"/>).
/// </summary>
public sealed class RelayIntegrationFactAttribute : FactAttribute
{
    public RelayIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(IntegrationFactAttribute.EnvironmentVariable) != "1"
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable)))
        {
            Skip = $"Set {IntegrationFactAttribute.EnvironmentVariable}=1, {OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable} and "
                + $"{RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable} to run the live relay test.";
        }
    }
}

/// <summary>
/// <see cref="CloudFileRelay"/> between the real Proton CLI and the real OneDrive, both ways
/// (docs/archive/PLAN-CLOUD-TRANSFER.md T1): Proton → OneDrive exercises Proton's `download --json` batch and
/// OneDrive's small and chunked uploads; OneDrive → Proton exercises Graph downloads and Proton's
/// `upload --json` batch. Works in throwaway folders on both sides and trashes them afterwards.
/// </summary>
[Collection("RealCli")]
public sealed class RealRelayTests : IDisposable
{
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;
    private readonly string _folderName = $"mpd-relay-{Guid.NewGuid():N}"[..20];
    private readonly string _localDir = Directory.CreateTempSubdirectory("mypersonaldrive-relay-integration").FullName;

    public RealRelayTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_localDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [RelayIntegrationFact]
    public async Task ProtonToOneDrive_AndBack_KeepsContentAndModifiedTime()
    {
        var cliPath = Environment.GetEnvironmentVariable("MYPERSONALDRIVE_CLI")
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Apps", "proton-drive");
        var protonService = new ProtonDriveService(new ProtonDriveCliExecutor(new FixedPathLocator(cliPath)));
        protonService.CommandStarted += (_, e) => _output.WriteLine($"$ {e.CommandText}");
        var proton = new ProtonDriveProvider(protonService);
        var authenticator = new GraphAuthenticator(
            Environment.GetEnvironmentVariable(OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable)!,
            new OneDriveTokenStore(Environment.GetEnvironmentVariable(RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable)!));
        var oneDrive = new OneDriveProvider(authenticator, new GraphHttpClient(authenticator));

        var protonFolder = $"/my-files/{_folderName}";
        var protonBack = $"{protonFolder}/back";
        var oneDriveFolder = $"/{_folderName}";
        var relay = new CloudFileRelay(new RelayStaging(_localDir));

        // Source files: two small, one over OneDrive's 4 MiB single-request ceiling, and one whose
        // name OneDrive rejects.
        var seed = Path.Combine(_localDir, "seed");
        Directory.CreateDirectory(seed);
        File.WriteAllText(Path.Combine(seed, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(seed, "b.txt"), "bravo");
        // Brackets read as a glob class by `filesystem upload` (PLAN-LOCAL-SYNC.md Appendix A #19):
        // the name a real "Copy to another drive" failed on.
        File.WriteAllText(Path.Combine(seed, "brackets[859].txt"), "brackets");
        File.WriteAllBytes(Path.Combine(seed, "large.bin"), Enumerable.Range(0, 5 * 1024 * 1024).Select(i => (byte)(i % 251)).ToArray());
        File.WriteAllText(Path.Combine(seed, "odd:name.txt"), "colon");
        foreach (var file in Directory.EnumerateFiles(seed))
        {
            File.SetLastWriteTimeUtc(file, Stamped);
        }

        try
        {
            await proton.Operations.CreateFolderAsync("/my-files", _folderName);
            await proton.Operations.CreateFolderAsync(protonFolder, "back");
            await proton.Operations.UploadFilesAsync(Directory.EnumerateFiles(seed).Order().ToList(), protonFolder, UploadConflictStrategy.Replace);
            await oneDrive.Operations.CreateFolderAsync("/", _folderName);

            await proton.RemoteView!.ResetRemoteCacheAsync();
            var protonFiles = (await proton.Operations.ListFolderAsync(protonFolder)).Where(item => !item.IsFolder).ToList();
            var there = await relay.RelayAsync(proton, protonFiles, oneDrive, oneDriveFolder);
            foreach (var result in there)
            {
                _output.WriteLine($"Proton → OneDrive {result.Source.Name}: {result.Outcome} {result.SkipReason} {result.Error}");
            }

            Assert.Equal(RelaySkipReason.NameNotAllowed, there.Single(r => r.Source.Name == "odd:name.txt").SkipReason);
            Assert.All(there.Where(r => r.Source.Name != "odd:name.txt"), r => Assert.Equal(RelayOutcome.Relayed, r.Outcome));

            var oneDriveFiles = await oneDrive.Operations.ListFolderAsync(oneDriveFolder);
            Assert.Equal(["a.txt", "b.txt", "brackets[859].txt", "large.bin"], oneDriveFiles.Select(i => i.Name).Order(StringComparer.Ordinal).ToArray());
            foreach (var item in oneDriveFiles)
            {
                Assert.Equal(Stamped, item.ModifiedAt!.Value.UtcDateTime);
                Assert.Equal(there.Single(r => r.Source.Name == item.Name).DestinationHash, item.ContentHash);
            }

            var back = await relay.RelayAsync(oneDrive, oneDriveFiles, proton, protonBack);
            foreach (var result in back)
            {
                _output.WriteLine($"OneDrive → Proton {result.Source.Name}: {result.Outcome} {result.SkipReason} {result.Error}");
            }

            Assert.All(back, r => Assert.Equal(RelayOutcome.Relayed, r.Outcome));
            await proton.RemoteView!.ResetRemoteCacheAsync();
            var returned = await proton.Operations.ListFolderAsync(protonBack);
            foreach (var original in protonFiles.Where(f => f.Name != "odd:name.txt"))
            {
                var copy = Assert.Single(returned, i => i.Name == original.Name);
                Assert.Equal(original.ContentHash, copy.ContentHash);
                Assert.Equal(Stamped, copy.ModifiedAt!.Value.UtcDateTime);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_localDir, RelayStaging.FolderName)));
        }
        finally
        {
            await TryAsync(() => proton.Operations.TrashItemAsync(protonFolder));
            await TryAsync(() => oneDrive.Operations.TrashItemAsync(oneDriveFolder));
        }
    }

    /// <summary>
    /// A drive-to-drive pair against the real services, run after run (T3b). The second run is the
    /// one that matters: it has to find nothing to do, which only holds if the destination
    /// fingerprint the runner records matches what OneDrive itself reports on the next scan (its
    /// QuickXor, its whole-second modified time).
    /// </summary>
    [RelayIntegrationFact]
    public async Task APair_SecondRunFindsNothing_ThenFollowsAnEditAndADeletion()
    {
        var cliPath = Environment.GetEnvironmentVariable("MYPERSONALDRIVE_CLI")
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Apps", "proton-drive");
        var protonService = new ProtonDriveService(new ProtonDriveCliExecutor(new FixedPathLocator(cliPath)));
        protonService.CommandStarted += (_, e) => _output.WriteLine($"$ {e.CommandText}");
        var proton = new ProtonDriveProvider(protonService);
        var authenticator = new GraphAuthenticator(
            Environment.GetEnvironmentVariable(OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable)!,
            new OneDriveTokenStore(Environment.GetEnvironmentVariable(RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable)!));
        var oneDrive = new OneDriveProvider(authenticator, new GraphHttpClient(authenticator));

        var protonFolder = $"/my-files/{_folderName}";
        var oneDriveFolder = $"/{_folderName}";
        var store = new RelayStateStore(Path.Combine(_localDir, "cache.db"));
        var runner = new RelayPairRunner(store, new CloudFileRelay(new RelayStaging(_localDir)));

        var seed = Path.Combine(_localDir, "seed");
        Directory.CreateDirectory(Path.Combine(seed, "sub"));
        File.WriteAllText(Path.Combine(seed, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(seed, "sub", "b.txt"), "bravo");
        foreach (var file in Directory.EnumerateFiles(seed, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, Stamped.AddMilliseconds(678));
        }

        try
        {
            await proton.Operations.CreateFolderAsync("/my-files", _folderName);
            await proton.Operations.UploadFilesAsync([Path.Combine(seed, "a.txt"), Path.Combine(seed, "sub")], protonFolder, UploadConflictStrategy.Replace);
            await oneDrive.Operations.CreateFolderAsync("/", _folderName);
            var pair = await store.AddPairAsync(new RelayPair(0, ProviderId.Proton, protonFolder, ProviderId.OneDrive, oneDriveFolder));

            async Task<RelayRunResult> RunAsync(string label)
            {
                var result = await runner.RunAsync(pair, proton, oneDrive);
                _output.WriteLine($"{label}: {result.Status} relayed={result.Relayed} adopted={result.Adopted} trashed={result.Trashed} conflicts={string.Join(", ", result.Conflicts)} notCopied={result.NotCopied.Count} failures={string.Join(", ", result.Failures)} error={result.Error}");
                return result;
            }

            var first = await RunAsync("first");
            Assert.Equal((SyncPairStatus.Ok, 2), (first.Status, first.Relayed));

            var second = await RunAsync("second");
            Assert.Equal((SyncPairStatus.Ok, 0, 0, 0), (second.Status, second.Relayed, second.Trashed, second.Conflicts.Count));

            File.WriteAllText(Path.Combine(seed, "a.txt"), "alpha, edited");
            File.SetLastWriteTimeUtc(Path.Combine(seed, "a.txt"), Stamped.AddDays(1));
            await proton.Operations.UploadFilesAsync([Path.Combine(seed, "a.txt")], protonFolder, UploadConflictStrategy.Replace);
            var edited = await RunAsync("after edit");
            Assert.Equal((SyncPairStatus.Ok, 1), (edited.Status, edited.Relayed));

            await proton.Operations.TrashItemAsync($"{protonFolder}/sub");
            var deleted = await RunAsync("after deletion");
            Assert.Equal((SyncPairStatus.Ok, 1), (deleted.Status, deleted.Trashed));
            Assert.Equal(["a.txt"], (await oneDrive.Operations.ListFolderAsync(oneDriveFolder)).Select(i => i.Name).ToArray());
        }
        finally
        {
            await TryAsync(() => proton.Operations.TrashItemAsync(protonFolder));
            await TryAsync(() => oneDrive.Operations.TrashItemAsync(oneDriveFolder));
        }
    }

    /// <summary>
    /// "Copy to another drive" over a tree of small folders, one call at a time and then with the
    /// default concurrency, in both directions (docs/archive/PLAN-CLOUD-TRANSFER.md T2b). Small folders are
    /// the case that ran one file at a time before: one batch per folder, and one folder after the
    /// other. Both copies have to arrive whole; the parallel one has to be faster.
    /// </summary>
    [RelayIntegrationFact]
    public async Task ATreeOfSmallFolders_CopiesFasterSideBySide_ThanOneAtATime()
    {
        var cliPath = Environment.GetEnvironmentVariable("MYPERSONALDRIVE_CLI")
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Apps", "proton-drive");
        var proton = new ProtonDriveProvider(new ProtonDriveService(new ProtonDriveCliExecutor(new FixedPathLocator(cliPath))));
        var authenticator = new GraphAuthenticator(
            Environment.GetEnvironmentVariable(OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable)!,
            new OneDriveTokenStore(Environment.GetEnvironmentVariable(RealOneDriveModifiedTimeTests.TokenDirectoryEnvironmentVariable)!));
        var oneDrive = new OneDriveProvider(authenticator, new GraphHttpClient(authenticator));

        const int folders = 6, filesPerFolder = 3;
        var protonFolder = $"/my-files/{_folderName}";
        var oneDriveFolder = $"/{_folderName}";
        var serial = new DriveCopier(new CloudFileRelay(new RelayStaging(_localDir), new RelayOptions(MaxConcurrency: 1)));
        var parallel = new DriveCopier(new CloudFileRelay(new RelayStaging(_localDir)));

        try
        {
            await oneDrive.Operations.CreateFolderAsync("/", _folderName);
            await oneDrive.Operations.CreateFolderAsync(oneDriveFolder, "tree");
            for (var f = 0; f < folders; f++)
            {
                var seed = Path.Combine(_localDir, "seed", $"f{f}");
                Directory.CreateDirectory(seed);
                for (var i = 0; i < filesPerFolder; i++)
                {
                    File.WriteAllBytes(Path.Combine(seed, $"f{f}-{i}.bin"), Enumerable.Range(0, 256 * 1024).Select(b => (byte)((b + f + i) % 251)).ToArray());
                }

                await oneDrive.Operations.CreateFolderAsync($"{oneDriveFolder}/tree", $"f{f}");
                await oneDrive.Operations.UploadFilesAsync(Directory.EnumerateFiles(seed).Order().ToList(), $"{oneDriveFolder}/tree/f{f}");
            }

            await proton.Operations.CreateFolderAsync("/my-files", _folderName);
            await proton.Operations.CreateFolderAsync(protonFolder, "serial");
            await proton.Operations.CreateFolderAsync(protonFolder, "parallel");
            await oneDrive.Operations.CreateFolderAsync(oneDriveFolder, "serial");
            await oneDrive.Operations.CreateFolderAsync(oneDriveFolder, "parallel");

            async Task<TimeSpan> CopyAsync(string label, DriveCopier copier, ICloudDriveProvider source, string sourceParent, ICloudDriveProvider destination, string destinationPath)
            {
                await (source.RemoteView?.ResetRemoteCacheAsync() ?? Task.CompletedTask);
                var tree = Assert.Single(await source.Operations.ListFolderAsync(sourceParent), item => item.Name == "tree");
                var started = DateTimeOffset.UtcNow;
                var results = await copier.CopyAsync(source, [tree], destination, destinationPath);
                var elapsed = DateTimeOffset.UtcNow - started;
                _output.WriteLine($"{label}: {results.Count} files in {elapsed.TotalSeconds:F1}s");
                Assert.Equal(folders * filesPerFolder, results.Count);
                Assert.All(results, result => Assert.Equal(RelayOutcome.Relayed, result.Outcome));
                return elapsed;
            }

            var toProtonSerial = await CopyAsync("OneDrive → Proton, one at a time", serial, oneDrive, oneDriveFolder, proton, $"{protonFolder}/serial");
            var toProtonParallel = await CopyAsync("OneDrive → Proton, side by side", parallel, oneDrive, oneDriveFolder, proton, $"{protonFolder}/parallel");
            var toOneDriveSerial = await CopyAsync("Proton → OneDrive, one at a time", serial, proton, $"{protonFolder}/parallel", oneDrive, $"{oneDriveFolder}/serial");
            var toOneDriveParallel = await CopyAsync("Proton → OneDrive, side by side", parallel, proton, $"{protonFolder}/parallel", oneDrive, $"{oneDriveFolder}/parallel");

            Assert.True(toProtonParallel < toProtonSerial, $"OneDrive → Proton side by side took {toProtonParallel}, one at a time {toProtonSerial}.");
            Assert.True(toOneDriveParallel < toOneDriveSerial, $"Proton → OneDrive side by side took {toOneDriveParallel}, one at a time {toOneDriveSerial}.");
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_localDir, RelayStaging.FolderName)));
        }
        finally
        {
            await TryAsync(() => proton.Operations.TrashItemAsync(protonFolder));
            await TryAsync(() => oneDrive.Operations.TrashItemAsync(oneDriveFolder));
        }
    }

    private async Task TryAsync(Func<Task> cleanup)
    {
        try
        {
            await cleanup();
        }
        catch (Exception ex)
        {
            _output.WriteLine($"Cleanup failed (not fatal to the test result): {ex.Message}");
        }
    }

    private sealed class FixedPathLocator(string path) : IProtonDriveCliLocator
    {
        public string Locate() => path;
    }
}
