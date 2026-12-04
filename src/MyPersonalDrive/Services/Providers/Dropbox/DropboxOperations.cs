using System.Text.Json;
using MyPersonalDrive.Models;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The Dropbox operations, one method per request (docs/PLAN-CLOUD-PROVIDERS.md §9.5, D5): listing, download,
/// upload (one request up to 8 MiB, an upload session above it), the folder and item operations, share links,
/// storage usage and thumbnails. Dropbox is path-addressed, so every method takes the app's own path and maps its
/// root (<c>/</c>) to the API's empty string through <see cref="DropboxPathSyntax.ToApiPath"/>, in this one class.
/// </summary>
public sealed class DropboxOperations : IDriveOperations, IStorageUsageSource, IThumbnailSource
{
    /// <summary>The largest file sent in one <c>files/upload</c> request. The API allows 150 MiB; this is our choice, so a big file is never held in one request.</summary>
    public const long SingleShotMaxBytes = 8L * 1024 * 1024;

    /// <summary>The size of one upload-session chunk: a multiple of 4 MiB, the rule for concurrent sessions, and the hash block size.</summary>
    public const int UploadChunkBytes = 8 * 1024 * 1024;

    /// <summary>How many times an upload session may resume from the offset Dropbox names before giving up (Google's 308 lesson, Appendix A2 #9).</summary>
    private const int MaxOffsetResumes = 3;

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

    // ---- uploads ----

    /// <summary>Uploads each file into <paramref name="parentPath"/>. Any failure is thrown; the batch method reports per file.</summary>
    public async Task UploadFilesAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
    {
        foreach (var localPath in localPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await UploadOneAsync(localPath, parentPath, strategy, cancellationToken);
        }
    }

    private async Task UploadOneAsync(string localPath, string parentPath, UploadConflictStrategy strategy, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(localPath);
        var info = new FileInfo(localPath);
        var length = info.Length; // a missing file is a FileNotFoundException here, before any request

        // Conflicts are decided on the server (§9.5): None and Skip both add without renaming and see a 409 on a
        // clash; Replace overwrites; KeepBoth adds and lets Dropbox rename. Identical content is never a conflict.
        var commit = new DropboxCommitInfo
        {
            Path = DropboxPathSyntax.ToApiPath(_paths.Combine(parentPath, name)),
            Mode = new DropboxTagged { Tag = strategy == UploadConflictStrategy.Replace ? "overwrite" : "add" },
            AutoRename = strategy == UploadConflictStrategy.KeepBoth,
            ClientModified = DropboxApiArg.FormatTimestamp(new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)),
        };

        try
        {
            if (length <= SingleShotMaxBytes)
            {
                await UploadSingleShotAsync(localPath, commit, cancellationToken);
            }
            else
            {
                await UploadInSessionAsync(localPath, commit, length, cancellationToken);
            }
        }
        catch (DriveException ex) when (ex.Kind == DriveErrorKind.AlreadyExists && strategy == UploadConflictStrategy.Skip)
        {
            // Proton's skip succeeds silently; Dropbox's add answers 409 conflict. Turning that back into success keeps
            // Skip the same from the caller's side (§9.5, the Graph asymmetry of §4.3).
        }
    }

    private async Task UploadSingleShotAsync(string localPath, DropboxCommitInfo commit, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(
            $"POST files/upload {Describe(commit.Path)}",
            () => DropboxHttpClient.CreateContent("files/upload", commit, AppJsonContext.Default.DropboxCommitInfo, new StreamContent(File.OpenRead(localPath))),
            cancellationToken);
    }

    /// <summary>
    /// A sequential upload session: <c>start</c> carries the first chunk, <c>append_v2</c> the middle ones and
    /// <c>finish</c> the last, with the commit. A file over <see cref="SingleShotMaxBytes"/> always has at least two chunks,
    /// so no request has an empty body. If Dropbox answers <c>incorrect_offset</c> the upload resumes from the offset it
    /// names, at most <see cref="MaxOffsetResumes"/> times.
    /// </summary>
    private async Task UploadInSessionAsync(string localPath, DropboxCommitInfo commit, long total, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        var buffer = new byte[UploadChunkBytes];
        string? sessionId = null;
        long offset = 0;
        var resumes = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = (int)Math.Min(UploadChunkBytes, total - offset);
            stream.Seek(offset, SeekOrigin.Begin);
            var read = await stream.ReadAtLeastAsync(buffer.AsMemory(0, length), length, throwOnEndOfStream: false, cancellationToken);
            if (read < length)
            {
                throw new IOException($"{Path.GetFileName(localPath)} changed while it was being uploaded.");
            }

            var isLast = offset + length >= total;
            try
            {
                if (sessionId is null)
                {
                    using var started = await _http.SendAsync(
                        "POST files/upload_session/start",
                        () => DropboxHttpClient.CreateContent("files/upload_session/start", new DropboxUploadSessionStartArg(), AppJsonContext.Default.DropboxUploadSessionStartArg, new ByteArrayContent(buffer, 0, length)),
                        cancellationToken);
                    var reply = JsonSerializer.Deserialize(await started.Content.ReadAsStringAsync(cancellationToken), AppJsonContext.Default.DropboxUploadSessionStartResult);
                    sessionId = reply is { SessionId.Length: > 0 } ? reply.SessionId : throw EmptyReply("POST files/upload_session/start", (int)started.StatusCode);
                }
                else if (isLast)
                {
                    var finish = new DropboxUploadSessionFinishArg { Cursor = new DropboxUploadSessionCursor { SessionId = sessionId, Offset = offset }, Commit = commit };
                    using var finished = await _http.SendAsync(
                        $"POST files/upload_session/finish {Describe(commit.Path)}",
                        () => DropboxHttpClient.CreateContent("files/upload_session/finish", finish, AppJsonContext.Default.DropboxUploadSessionFinishArg, new ByteArrayContent(buffer, 0, length)),
                        cancellationToken);
                    return;
                }
                else
                {
                    var append = new DropboxUploadSessionAppendArg { Cursor = new DropboxUploadSessionCursor { SessionId = sessionId, Offset = offset } };
                    using var appended = await _http.SendAsync(
                        "POST files/upload_session/append_v2",
                        () => DropboxHttpClient.CreateContent("files/upload_session/append_v2", append, AppJsonContext.Default.DropboxUploadSessionAppendArg, new ByteArrayContent(buffer, 0, length)),
                        cancellationToken);
                }

                offset += length;
            }
            catch (DriveException ex) when (sessionId is not null
                && resumes < MaxOffsetResumes
                && TryReadCorrectOffset(ex.Stderr, out var correct)
                && correct >= 0 && correct <= total && correct != offset)
            {
                resumes++;
                offset = correct;
            }
        }
    }

    /// <summary>The <c>correct_offset</c> in an <c>incorrect_offset</c> error body, wherever the union nests it.</summary>
    internal static bool TryReadCorrectOffset(string errorBody, out long correctOffset)
    {
        correctOffset = 0;
        if (string.IsNullOrWhiteSpace(errorBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(errorBody);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && TryFindNumber(error, "correct_offset", out correctOffset);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryFindNumber(JsonElement element, string name, out long value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == name && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out value))
            {
                return true;
            }

            if (TryFindNumber(property.Value, name, out value))
            {
                return true;
            }
        }

        return false;
    }

    // ---- folders and items ----

    public async Task TrashItemAsync(string path, CancellationToken cancellationToken = default)
    {
        var arg = new DropboxPathRequest { Path = DropboxPathSyntax.ToApiPath(path) };
        using var response = await _http.SendAsync(
            $"POST files/delete_v2 {Describe(arg.Path)}",
            () => DropboxHttpClient.CreateRpc("files/delete_v2", arg, AppJsonContext.Default.DropboxPathRequest),
            cancellationToken);
    }

    public async Task CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default)
    {
        var arg = new DropboxCreateFolderRequest { Path = DropboxPathSyntax.ToApiPath(_paths.Combine(parentPath, name)) };
        using var response = await _http.SendAsync(
            $"POST files/create_folder_v2 {Describe(arg.Path)}",
            () => DropboxHttpClient.CreateRpc("files/create_folder_v2", arg, AppJsonContext.Default.DropboxCreateFolderRequest),
            cancellationToken);
    }

    /// <summary>
    /// One <c>move_v2</c>. A name that differs only in case is two moves, through a temporary name, because Dropbox
    /// does not support a case-only rename in one (§9.3); if the second fails the first is undone and the failure is thrown.
    /// </summary>
    public async Task RenameItemAsync(string path, string newName, CancellationToken cancellationToken = default)
    {
        var currentName = PathName(path);
        if (string.Equals(currentName, newName, StringComparison.Ordinal))
        {
            return;
        }

        var parent = ParentOf(path);
        var target = _paths.Combine(parent, newName);
        if (!string.Equals(currentName, newName, StringComparison.OrdinalIgnoreCase))
        {
            await RelocateAsync("move_v2", path, target, cancellationToken);
            return;
        }

        var temporary = _paths.Combine(parent, $"{currentName}.{Guid.NewGuid():N}.renaming");
        await RelocateAsync("move_v2", path, temporary, cancellationToken);
        try
        {
            await RelocateAsync("move_v2", temporary, target, cancellationToken);
        }
        catch
        {
            try
            {
                await RelocateAsync("move_v2", temporary, path, CancellationToken.None);
            }
            catch (DriveException)
            {
                // Best effort: the original failure is the one worth reporting.
            }

            throw;
        }
    }

    /// <summary>One <c>move_v2</c> per item, to <c>target/name</c>: there is no target id to look up, unlike Graph.</summary>
    public async Task MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken = default)
    {
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RelocateAsync("move_v2", path, _paths.Combine(targetParentPath, PathName(path)), cancellationToken);
        }
    }

    /// <summary><c>copy_v2</c> is synchronous (§9.5), so there is nothing to poll.</summary>
    public Task CopyItemAsync(string sourcePath, string targetParentPath, string? newName = null, CancellationToken cancellationToken = default)
        => RelocateAsync("copy_v2", sourcePath, _paths.Combine(targetParentPath, newName ?? PathName(sourcePath)), cancellationToken);

    private async Task RelocateAsync(string endpoint, string fromPath, string toPath, CancellationToken cancellationToken)
    {
        var arg = new DropboxRelocationRequest { FromPath = DropboxPathSyntax.ToApiPath(fromPath), ToPath = DropboxPathSyntax.ToApiPath(toPath) };
        using var response = await _http.SendAsync(
            $"POST files/{endpoint} {Describe(arg.FromPath)} -> {Describe(arg.ToPath)}",
            () => DropboxHttpClient.CreateRpc($"files/{endpoint}", arg, AppJsonContext.Default.DropboxRelocationRequest),
            cancellationToken);
    }

    // ---- share links ----

    /// <summary>
    /// A shared link for the item. If one already exists Dropbox answers 409 <c>shared_link_already_exists</c>, which carries
    /// the existing link's metadata; its <c>url</c> is used, or <c>list_shared_links</c> asked when the error has none.
    /// </summary>
    public async Task<string> CreateShareLinkAsync(string path, CancellationToken cancellationToken = default)
    {
        var arg = new DropboxPathRequest { Path = DropboxPathSyntax.ToApiPath(path) };
        try
        {
            var link = await SendForAsync(
                $"POST sharing/create_shared_link_with_settings {Describe(arg.Path)}",
                () => DropboxHttpClient.CreateRpc("sharing/create_shared_link_with_settings", arg, AppJsonContext.Default.DropboxPathRequest),
                AppJsonContext.Default.DropboxSharedLink,
                cancellationToken);
            return link.Url is { Length: > 0 } url ? url : throw EmptyReply("POST sharing/create_shared_link_with_settings", 200);
        }
        catch (DriveException ex) when (DropboxErrorClassifier.CollectTags(ex.Stderr).Contains("shared_link_already_exists"))
        {
            if (TryReadUrl(ex.Stderr) is { } existing)
            {
                return existing;
            }

            var list = new DropboxListSharedLinksRequest { Path = arg.Path };
            var links = await SendForAsync(
                $"POST sharing/list_shared_links {Describe(arg.Path)}",
                () => DropboxHttpClient.CreateRpc("sharing/list_shared_links", list, AppJsonContext.Default.DropboxListSharedLinksRequest),
                AppJsonContext.Default.DropboxListSharedLinksResult,
                cancellationToken);
            var found = links.Links.FirstOrDefault(l => l.Url.Length > 0)?.Url;
            if (found is null)
            {
                throw;
            }

            return found;
        }
    }

    /// <summary>The first <c>url</c> string under an error body's <c>error</c>, wherever the union nests it.</summary>
    internal static string? TryReadUrl(string errorBody)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(errorBody);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error)
                ? FindString(error, "url")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FindString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name == name && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }

            if (FindString(property.Value, name) is { } found)
            {
                return found;
            }
        }

        return null;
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

    /// <summary>The folder a path is in: <c>/</c> for an item at the root.</summary>
    private static string ParentOf(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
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
