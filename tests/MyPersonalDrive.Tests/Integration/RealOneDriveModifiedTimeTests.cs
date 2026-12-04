using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers.OneDrive;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// Live check that an upload keeps the local file's modified time on OneDrive, through both the
/// small `PUT` + `PATCH` path and the chunked upload-session path (docs/archive/PLAN-CLOUD-TRANSFER.md A5).
/// Unlike <see cref="RealOneDriveAuthTests"/> it signs in with nothing: it reuses a token store that
/// is already signed in, normally the app's own folder (<c>~/.config/MyPersonalDrive</c>), so
/// <see cref="TokenDirectoryEnvironmentVariable"/> must be set too. Uploads two files to the
/// account's root and trashes them afterwards (trash, never permanent delete).
/// </summary>
public sealed class RealOneDriveModifiedTimeTests : IDisposable
{
    public const string TokenDirectoryEnvironmentVariable = "MYPERSONALDRIVE_ONEDRIVE_TOKEN_DIR";

    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Directory.CreateTempSubdirectory("mypersonaldrive-onedrive-mtime").FullName;

    public RealOneDriveModifiedTimeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [OneDriveIntegrationFact]
    public async Task Upload_KeepsTheLocalModifiedTime_ForASmallAndALargeFile()
    {
        var tokenDirectory = Environment.GetEnvironmentVariable(TokenDirectoryEnvironmentVariable);
        Assert.False(string.IsNullOrWhiteSpace(tokenDirectory), $"Set {TokenDirectoryEnvironmentVariable} to a folder holding a signed-in onedrive-token.json.");
        var clientId = Environment.GetEnvironmentVariable(OneDriveIntegrationFactAttribute.ClientIdEnvironmentVariable)!;
        var operations = new OneDriveOperations(new GraphHttpClient(new GraphAuthenticator(clientId, new OneDriveTokenStore(tokenDirectory!))));

        var stamped = new DateTime(2020, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc);
        var prefix = $"mypersonaldrive-mtime-{Guid.NewGuid():N}";
        var small = Path.Combine(_tempDir, $"{prefix}-small.txt");
        var large = Path.Combine(_tempDir, $"{prefix}-large.bin");
        await File.WriteAllTextAsync(small, "modified time check");
        // Over the 4 MiB single-request ceiling, so this one goes through an upload session.
        await File.WriteAllBytesAsync(large, new byte[5 * 1024 * 1024]);
        File.SetLastWriteTimeUtc(small, stamped);
        File.SetLastWriteTimeUtc(large, stamped);

        try
        {
            await operations.UploadFilesAsync([small, large], "/", UploadConflictStrategy.Replace);

            var root = await operations.ListFolderAsync("/");
            foreach (var localPath in new[] { small, large })
            {
                var name = Path.GetFileName(localPath);
                var uploaded = Assert.Single(root, item => item.Name == name);
                _output.WriteLine($"{name}: local {stamped:O}, OneDrive {uploaded.ModifiedAt:O}");
                Assert.NotNull(uploaded.ModifiedAt);
                Assert.True((uploaded.ModifiedAt!.Value - stamped).Duration() < TimeSpan.FromSeconds(1),
                    $"{name} came back as {uploaded.ModifiedAt:O}, not {stamped:O}.");
            }
        }
        finally
        {
            foreach (var localPath in new[] { small, large })
            {
                try
                {
                    await operations.TrashItemAsync($"/{Path.GetFileName(localPath)}");
                }
                catch (Exception ex)
                {
                    _output.WriteLine($"Cleanup trash failed (not fatal to the test result): {ex.Message}");
                }
            }
        }
    }
}
