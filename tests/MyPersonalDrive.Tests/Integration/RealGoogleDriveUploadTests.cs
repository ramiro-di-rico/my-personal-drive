using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.GoogleDrive;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// Needs a signed-in Google Drive token store: <c>MYPERSONALDRIVE_GOOGLE_INTEGRATION=1</c>, the
/// app's client id and secret, and the folder holding <c>google-drive-token.json</c>.
/// </summary>
public sealed class GoogleDriveIntegrationFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "MYPERSONALDRIVE_GOOGLE_INTEGRATION";
    public const string ClientIdEnvironmentVariable = "MYPERSONALDRIVE_GOOGLE_CLIENT_ID";
    public const string ClientSecretEnvironmentVariable = "MYPERSONALDRIVE_GOOGLE_CLIENT_SECRET";
    public const string TokenDirectoryEnvironmentVariable = "MYPERSONALDRIVE_GOOGLE_TOKEN_DIR";

    public GoogleDriveIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1"
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ClientIdEnvironmentVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ClientSecretEnvironmentVariable))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenDirectoryEnvironmentVariable)))
        {
            Skip = $"Set {EnvironmentVariable}=1, {ClientIdEnvironmentVariable}, {ClientSecretEnvironmentVariable} and {TokenDirectoryEnvironmentVariable} to run this test.";
        }
    }
}

/// <summary>
/// Google Drive's resumable upload against the real service, in a throwaway folder it trashes
/// afterwards. Found by a real "Copy to another drive" whose files over 5 MiB all failed "at byte 0".
/// </summary>
public sealed class RealGoogleDriveUploadTests : IDisposable
{
    private static readonly DateTime Stamped = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;
    private readonly string _folderName = $"mpd-google-{Guid.NewGuid():N}"[..20];
    private readonly string _localDir = Directory.CreateTempSubdirectory("mypersonaldrive-google-integration").FullName;

    public RealGoogleDriveUploadTests(ITestOutputHelper output)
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

    [GoogleDriveIntegrationFact]
    public async Task AFileOfSeveralChunks_UploadsWhole_AndReplacesWhole()
    {
        var authenticator = new GoogleDriveAuthenticator(
            Environment.GetEnvironmentVariable(GoogleDriveIntegrationFactAttribute.ClientIdEnvironmentVariable)!,
            Environment.GetEnvironmentVariable(GoogleDriveIntegrationFactAttribute.ClientSecretEnvironmentVariable)!,
            new GoogleDriveTokenStore(Environment.GetEnvironmentVariable(GoogleDriveIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!));
        var google = new GoogleDriveProvider(authenticator, new GoogleDriveHttpClient(authenticator));

        // Over the 5 MiB multipart ceiling, and not a multiple of the 2 MiB chunk: three full
        // chunks and a short last one.
        var local = Path.Combine(_localDir, "large.bin");
        File.WriteAllBytes(local, Enumerable.Range(0, (7 * 1024 * 1024) + 123).Select(i => (byte)(i % 251)).ToArray());
        File.SetLastWriteTimeUtc(local, Stamped);
        var hash = await ContentHashers.For(RemoteHashAlgorithm.Sha256)!.ComputeAsync(local);

        try
        {
            await google.Operations.CreateFolderAsync("/", _folderName);
            await google.Operations.UploadFilesAsync([local], $"/{_folderName}");
            var uploaded = Assert.Single(await google.Operations.ListFolderAsync($"/{_folderName}"));
            _output.WriteLine($"uploaded {uploaded.Name} {uploaded.Size} {uploaded.ModifiedAt:O}");
            Assert.Equal(new FileInfo(local).Length, uploaded.Size);
            Assert.Equal(hash, uploaded.ContentHash);
            Assert.Equal(Stamped, uploaded.ModifiedAt!.Value.UtcDateTime);

            File.WriteAllBytes(local, Enumerable.Range(0, (6 * 1024 * 1024) + 7).Select(i => (byte)(i % 13)).ToArray());
            await google.Operations.UploadFilesAsync([local], $"/{_folderName}", UploadConflictStrategy.Replace);
            var replaced = Assert.Single(await google.Operations.ListFolderAsync($"/{_folderName}"));
            Assert.Equal(new FileInfo(local).Length, replaced.Size);
            Assert.Equal(await ContentHashers.For(RemoteHashAlgorithm.Sha256)!.ComputeAsync(local), replaced.ContentHash);
        }
        finally
        {
            try
            {
                await google.Operations.TrashItemAsync($"/{_folderName}");
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Cleanup failed (not fatal to the test result): {ex.Message}");
            }
        }
    }
}
