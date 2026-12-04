using System.Text.Json;
using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The Dropbox operations, one method per request (docs/PLAN-CLOUD-PROVIDERS.md §9.5, D5). This part is the
/// read side: listing, download, storage usage and thumbnails. The write side joins it in P11.8, and the class
/// only declares <see cref="IDriveOperations"/> once it implements all of it. Dropbox is path-addressed, so every
/// method takes the app's own path and maps its root (<c>/</c>) to the API's empty string through
/// <see cref="DropboxPathSyntax.ToApiPath"/>, in this one class.
/// </summary>
public sealed class DropboxOperations : IStorageUsageSource, IThumbnailSource
{
    /// <summary>The most entries Dropbox returns per listing call. Tests and the live check pass a smaller page to force paging.</summary>
    public const int MaxListPageSize = 2000;

    /// <summary>
    /// The extensions <c>get_thumbnail_v2</c> accepts, and its size ceiling: "less than 20 MB" is taken as 20,000,000
    /// bytes, the stricter reading. A file outside them is not asked for a thumbnail at all.
    /// </summary>
    private static readonly HashSet<string> ThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".tiff", ".tif", ".gif", ".webp", ".ppm", ".bmp",
    };

    private const long ThumbnailMaxBytes = 20_000_000;

    private readonly DropboxHttpClient _http;
    private readonly DropboxPathSyntax _paths = new();
    private readonly int _listPageSize;

    public DropboxOperations(DropboxHttpClient http, int listPageSize = MaxListPageSize)
    {
        _http = http;
        _listPageSize = Math.Clamp(listPageSize, 1, MaxListPageSize);
    }

    /// <summary>
    /// Lists one folder, following <c>has_more</c> to the end: a partial listing reads as a remote deletion to
    /// the sync reconciler (§9.5, the same rule every provider's listing follows).
    /// </summary>
    public async Task<IReadOnlyList<DriveItem>> ListFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        var items = new List<DriveItem>();
        var apiPath = DropboxPathSyntax.ToApiPath(path);

        var request = new DropboxListFolderRequest { Path = apiPath, Limit = _listPageSize };
        var page = await SendForAsync(
            $"POST files/list_folder {Describe(apiPath)}",
            () => DropboxHttpClient.CreateRpc("files/list_folder", request, AppJsonContext.Default.DropboxListFolderRequest),
            AppJsonContext.Default.DropboxListFolderResult,
            cancellationToken);
        AddEntries(items, page, path);

        while (page.HasMore)
        {
            var next = new DropboxListFolderContinueRequest { Cursor = page.Cursor };
            page = await SendForAsync(
                $"POST files/list_folder/continue {Describe(apiPath)}",
                () => DropboxHttpClient.CreateRpc("files/list_folder/continue", next, AppJsonContext.Default.DropboxListFolderContinueRequest),
                AppJsonContext.Default.DropboxListFolderResult,
                cancellationToken);
            AddEntries(items, page, path);
        }

        return items;
    }

    /// <summary>
    /// Downloads one file into <paramref name="localFolder"/> under its own name. The bytes land in a <c>.part</c> file
    /// first (the sync engine ignores that suffix) and replace the target only once they are all there, so a failed or
    /// cancelled download never leaves half a file under the real name.
    /// </summary>
    public async Task DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken = default)
    {
        var apiPath = DropboxPathSyntax.ToApiPath(path);
        var arg = new DropboxPathRequest { Path = apiPath };
        using var response = await _http.SendAsync(
            $"POST files/download {Describe(apiPath)}",
            () => DropboxHttpClient.CreateContent("files/download", arg, AppJsonContext.Default.DropboxPathRequest),
            cancellationToken);

        Directory.CreateDirectory(localFolder);
        var localPath = Path.Combine(localFolder, PathName(path));
        var partPath = localPath + ".part";
        try
        {
            await using (var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await response.Content.CopyToAsync(target, cancellationToken);
            }

            File.Move(partPath, localPath, overwrite: true);
        }
        catch (HttpRequestException ex)
        {
            // The connection dropped after the headers: HttpClient reports that from the body copy, outside
            // the client's own handling, so it is made the same Network DriveException every other failure is.
            TryDelete(partPath);
            throw new DriveException($"POST files/download {Describe(apiPath)}", exitCode: 1, stdout: string.Empty, stderr: ex.Message, ex.Message, DriveErrorKind.Network);
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    /// <summary>
    /// The account's used space, and its total when Dropbox reports one (<c>allocation.individual.allocated</c> or
    /// <c>allocation.team.allocated</c>). A team allocation is the team's total, not this user's share, which is as
    /// close as the API gets.
    /// </summary>
    public async Task<StorageUsage> GetStorageUsageAsync(CancellationToken cancellationToken = default)
    {
        var usage = await SendForAsync(
            "POST users/get_space_usage",
            () => DropboxHttpClient.CreateRpc("users/get_space_usage"),
            AppJsonContext.Default.DropboxSpaceUsage,
            cancellationToken);

        return new StorageUsage(usage.Used, usage.Allocation?.Allocated is > 0 ? usage.Allocation.Allocated : null);
    }

    /// <summary>
    /// A JPEG thumbnail (<c>w640h480</c>, the smallest size at least <see cref="IThumbnailSource.PreferredPixels"/> wide),
    /// or null when the file can't have one. Only some image types under 20 MB can, so anything else is filtered out
    /// before a request is made, and a 409 from Dropbox is an answer ("no thumbnail"), not a failure.
    /// </summary>
    public async Task<byte[]?> GetThumbnailAsync(DriveItem item, CancellationToken cancellationToken = default)
    {
        if (item.IsFolder || item.Size is >= ThumbnailMaxBytes || !ThumbnailExtensions.Contains(Path.GetExtension(item.Name)))
        {
            return null;
        }

        var apiPath = DropboxPathSyntax.ToApiPath(item.Path);
        var arg = new DropboxThumbnailArg { Resource = new DropboxPathResource { Path = apiPath } };
        try
        {
            using var response = await _http.SendAsync(
                $"POST files/get_thumbnail_v2 {Describe(apiPath)}",
                () => DropboxHttpClient.CreateContent("files/get_thumbnail_v2", arg, AppJsonContext.Default.DropboxThumbnailArg),
                cancellationToken);
            return await response.Content.ReadAsByteArrayAsync(cancellationToken);
        }
        catch (DriveException ex) when (ex.ExitCode == 409)
        {
            return null;
        }
    }

    private async Task<T> SendForAsync<T>(string label, Func<HttpRequestMessage> requestFactory, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        using var response = await _http.SendAsync(label, requestFactory, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize(body, typeInfo)
                ?? throw EmptyReply(label, (int)response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new DriveException(label, (int)response.StatusCode, string.Empty, body, $"Dropbox returned a reply that could not be read: {ex.Message}", DriveErrorKind.Unknown);
        }
    }

    private static DriveException EmptyReply(string label, int status)
        => new(label, status, string.Empty, string.Empty, "Dropbox returned an empty reply.", DriveErrorKind.Unknown);

    private void AddEntries(List<DriveItem> items, DropboxListFolderResult page, string parentPath)
    {
        foreach (var entry in page.Entries)
        {
            // A listing never asks for deleted entries; anything else Dropbox might add later is not ours to guess at.
            if (entry.Tag is "file" or "folder")
            {
                items.Add(ToDriveItem(entry, parentPath));
            }
        }
    }

    /// <summary>
    /// The mapping of §9.5. The path is built from the parent and the name, not read from <c>path_display</c>, which can
    /// be wrongly cased "in rare instances". The modified time is the one the client claimed, not the server's.
    /// </summary>
    private DriveItem ToDriveItem(DropboxMetadata entry, string parentPath)
    {
        var isFolder = entry.Tag == "folder";
        return new DriveItem(
            Path: _paths.Combine(parentPath, entry.Name),
            Name: entry.Name,
            IsFolder: isFolder,
            Size: isFolder ? null : entry.Size,
            ModifiedAt: isFolder ? null : entry.ClientModified ?? entry.ServerModified,
            Owner: null,
            IsShared: entry.SharingInfo is not null,
            NodeId: string.IsNullOrEmpty(entry.Id) ? null : entry.Id,
            ContentHash: isFolder || string.IsNullOrEmpty(entry.ContentHash) ? null : entry.ContentHash,
            IsRemoteOnlyDocument: !isFolder && entry.IsDownloadable == false);
    }

    private static string PathName(string path)
    {
        var trimmed = path.TrimEnd('/');
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    private static string Describe(string apiPath) => apiPath.Length == 0 ? "/" : apiPath;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
