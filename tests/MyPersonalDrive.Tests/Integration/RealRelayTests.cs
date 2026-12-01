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
/// (docs/PLAN-CLOUD-TRANSFER.md T1): Proton → OneDrive exercises Proton's `download --json` batch and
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
            Assert.Equal(["a.txt", "b.txt", "large.bin"], oneDriveFiles.Select(i => i.Name).Order().ToArray());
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
