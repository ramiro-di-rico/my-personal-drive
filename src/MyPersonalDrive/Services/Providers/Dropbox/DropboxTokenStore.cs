using System.Text.Json;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// Persists the refresh/access token pair to <c>dropbox-token.json</c> under
/// <see cref="AppSettingsService.BaseFolder"/>, mode 0600. This is at-rest plaintext, the same accepted
/// risk as OneDrive's and Google's token files (docs/PLAN-CLOUD-PROVIDERS.md §9.1, R3).
/// </summary>
/// <remarks>
/// One difference from <c>OneDriveTokenStore</c>: the file is created owner-only and replaced by a rename,
/// not written with the default permissions and chmod-ed afterwards, so the token is never readable by
/// anyone else, not even for an instant, and a crash mid-write cannot leave half a token behind.
/// </remarks>
public sealed class DropboxTokenStore
{
    public const string FileName = "dropbox-token.json";

    private readonly string _folder;
    private readonly string _tokenPath;

    public DropboxTokenStore(string baseFolder)
    {
        _folder = baseFolder;
        _tokenPath = Path.Combine(baseFolder, FileName);
    }

    public StoredDropboxToken? Load()
    {
        if (!File.Exists(_tokenPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_tokenPath);
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.StoredDropboxToken);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable token file degrades to "signed out" rather than crashing the
            // provider: the user signs in again, as after an expired refresh token.
            return null;
        }
    }

    public void Save(StoredDropboxToken token)
    {
        Directory.CreateDirectory(_folder);
        var json = JsonSerializer.Serialize(token, AppJsonContext.Default.StoredDropboxToken);
        var temp = _tokenPath + ".tmp";

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(json);
        }

        // UnixCreateMode only applies to a file that did not exist; a leftover temp file keeps its old mode.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, _tokenPath, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            File.Delete(_tokenPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>What <see cref="DropboxTokenStore"/> persists to disk: an absolute expiry, not a seconds-from-now one.</summary>
public sealed class StoredDropboxToken
{
    public string AccessToken { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The signed-in account's email from <c>get_current_account</c>, shown in the settings card.</summary>
    public string? AccountLabel { get; set; }
}
