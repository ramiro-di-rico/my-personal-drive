using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// P11.7's live checks (docs/PLAN-CLOUD-PROVIDERS.md): the read side of <see cref="DropboxOperations"/> against the real
/// service, using the token <see cref="RealDropboxAuthTests"/> stored. Everything here only reads. The one file it
/// downloads goes to a temporary folder that is deleted afterwards. File and folder names are never logged; the
/// output is shapes and counts, which is what Appendix A3 records.
/// </summary>
public sealed class RealDropboxReadTests : IDisposable
{
    private const long MaxDownloadBytes = 40L * 1024 * 1024;

    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Directory.CreateTempSubdirectory("mypersonaldrive-dropbox-read").FullName;

    public RealDropboxReadTests(ITestOutputHelper output)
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

    private (DropboxOperations Operations, Func<int, DropboxOperations> Paged, HttpClient Http, DropboxTokenStore Store) Open()
    {
        var appKey = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.AppKeyEnvironmentVariable)!;
        var store = new DropboxTokenStore(Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!);
        Assert.True(store.Load() is not null, "No stored token: run RealDropboxAuthTests first (it needs the browser).");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var client = new DropboxHttpClient(new DropboxAuthenticator(appKey, store, http), http);
        return (new DropboxOperations(client), size => new DropboxOperations(client, listPageSize: size), http, store);
    }

    /// <summary>The root's own items plus those of the first folder below it: this account keeps its files one level down.</summary>
    private static async Task<List<DriveItem>> RootAndFirstFolderAsync(DropboxOperations operations)
    {
        var root = (await operations.ListFolderAsync("/")).ToList();
        var folder = root.FirstOrDefault(i => i.IsFolder);
        if (folder is not null)
        {
            root.AddRange(await operations.ListFolderAsync(folder.Path));
        }

        return root;
    }

    [DropboxIntegrationFact]
    public async Task ListingShape_IsRecorded_WithoutAnyNames()
    {
        var (operations, _, http, store) = Open();
        await operations.GetStorageUsageAsync(); // makes sure the token is fresh

        // The first folder below the root, since this account keeps its files there; its path is not logged.
        var firstFolder = (await operations.ListFolderAsync("/")).FirstOrDefault(i => i.IsFolder)?.Path ?? "/";
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.dropboxapi.com/2/files/list_folder")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { path = DropboxPathSyntax.ToApiPath(firstFolder), recursive = false, limit = 2000, include_non_downloadable_files = true }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", store.Load()!.AccessToken);
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        using var document = JsonDocument.Parse(body);
        _output.WriteLine($"top-level keys: {string.Join(", ", document.RootElement.EnumerateObject().Select(p => p.Name))}; has_more={document.RootElement.GetProperty("has_more")}");
        var entries = document.RootElement.GetProperty("entries").EnumerateArray().ToList();
        _output.WriteLine($"entries: {entries.Count}");
        foreach (var group in entries.GroupBy(e => e.GetProperty(".tag").GetString()))
        {
            var keys = group.SelectMany(e => e.EnumerateObject().Select(p => p.Name)).Distinct().Order();
            _output.WriteLine($"  .tag={group.Key} ({group.Count()}): keys = {string.Join(", ", keys)}");
        }

        static string Shape(string value) => Regex.Replace(value, "[0-9]", "9");
        var files = entries.Where(e => e.GetProperty(".tag").GetString() == "file").ToList();
        if (files.Count > 0)
        {
            var first = files[0];
            _output.WriteLine($"  id shape: {Regex.Replace(first.GetProperty("id").GetString()!, "[A-Za-z0-9_-]{4,}", "<id>")}");
            _output.WriteLine($"  client_modified shape: {Shape(first.GetProperty("client_modified").GetString()!)}");
            _output.WriteLine($"  content_hash lengths: {string.Join(",", files.Where(f => f.TryGetProperty("content_hash", out _)).Select(f => f.GetProperty("content_hash").GetString()!.Length).Distinct())}");
            _output.WriteLine($"  files with is_downloadable=false: {files.Count(f => f.TryGetProperty("is_downloadable", out var d) && !d.GetBoolean())}; with sharing_info: {files.Count(f => f.TryGetProperty("sharing_info", out _))}");
        }

        _output.WriteLine($"  folders with sharing_info: {entries.Count(e => e.GetProperty(".tag").GetString() == "folder" && e.TryGetProperty("sharing_info", out _))}");
    }

    [DropboxIntegrationFact]
    public async Task AListing_IsTheSame_WhetherItComesInOnePageOrInSeveral()
    {
        var (operations, paged, _, _) = Open();
        var root = await operations.ListFolderAsync("/");

        // The root of this account holds one folder, so paging is exercised on the folder below it.
        var target = root.Count > 2 ? "/" : root.FirstOrDefault(i => i.IsFolder)?.Path ?? "/";
        var whole = await operations.ListFolderAsync(target);
        var pageSize = Math.Max(1, whole.Count / 4);
        var pages = await paged(pageSize).ListFolderAsync(target);

        var calls = (whole.Count + pageSize - 1) / pageSize;
        _output.WriteLine($"listing of {(target == "/" ? "the root" : "a folder")}: {whole.Count} items in one call; {pages.Count} items in about {calls} calls of {pageSize}");
        Assert.Equal(whole.Select(i => i.Path).Order(), pages.Select(i => i.Path).Order());
        Assert.All(whole, i => Assert.StartsWith(target == "/" ? "/" : target + "/", i.Path));
        if (whole.Count < 3)
        {
            _output.WriteLine("NOTE: fewer than three items, so paging was not exercised live.");
        }
    }

    [DropboxIntegrationFact]
    public async Task AFolderBelowTheRoot_ListsWithItsOwnPaths_AndTheTestFolderIsReachableInAnyCase()
    {
        var (operations, _, _, _) = Open();
        var root = await operations.ListFolderAsync("/");
        var folder = root.FirstOrDefault(i => i.IsFolder);

        if (folder is not null)
        {
            var children = await operations.ListFolderAsync(folder.Path);
            _output.WriteLine($"first folder lists {children.Count} items");
            Assert.All(children, c => Assert.StartsWith(folder.Path + "/", c.Path));
        }

        try
        {
            var test = await operations.ListFolderAsync("/MyPersonalDrive-test");
            var lower = await operations.ListFolderAsync("/mypersonaldrive-test");
            _output.WriteLine($"/MyPersonalDrive-test lists {test.Count} items; the lower-case spelling lists {lower.Count}");
            Assert.Equal(test.Count, lower.Count);
        }
        catch (DriveException ex) when (ex.Kind == DriveErrorKind.NotFound)
        {
            _output.WriteLine("NOTE: /MyPersonalDrive-test does not exist yet; P11.8's live check creates it.");
        }
    }

    [DropboxIntegrationFact]
    public async Task ADownloadedFile_HasTheListedSize_AndItsContentHashMatchesDropboxs()
    {
        var (operations, _, _, _) = Open();
        var root = await RootAndFirstFolderAsync(operations);
        var candidates = root.Where(i => !i.IsFolder && !i.IsRemoteOnlyDocument && i.Size is > 0 && i.Size <= MaxDownloadBytes && i.ContentHash is not null).ToList();
        if (candidates.Count == 0)
        {
            _output.WriteLine("NOTE: no suitable file in the root; the download check was not exercised.");
            return;
        }

        // Prefer a file over one 4 MiB block: that is the case where the hash is not just SHA-256 of a SHA-256.
        var file = candidates.Where(c => c.Size > DropboxContentHasher.BlockSize).OrderBy(c => c.Size).FirstOrDefault() ?? candidates.OrderByDescending(c => c.Size).First();
        var blocks = (file.Size!.Value + DropboxContentHasher.BlockSize - 1) / DropboxContentHasher.BlockSize;
        _output.WriteLine($"downloading one file: {file.Size} bytes, {blocks} hash block(s)");

        await operations.DownloadFileAsync(file.Path, _tempDir);

        var local = Path.Combine(_tempDir, file.Name);
        Assert.Equal(file.Size, new FileInfo(local).Length);
        Assert.Equal(file.ContentHash, await new DropboxContentHasher().ComputeAsync(local));
        Assert.Equal([local], Directory.GetFiles(_tempDir));
        _output.WriteLine("local content hash equals Dropbox's content_hash");
    }

    [DropboxIntegrationFact]
    public async Task AThumbnailOfARealImage_IsAJpeg_AndFilesThatCantHaveOneGetNone()
    {
        var (operations, _, _, _) = Open();
        var root = await RootAndFirstFolderAsync(operations);
        var image = root.FirstOrDefault(i => !i.IsFolder && new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(i.Name).ToLowerInvariant()) && i.Size is > 0 and < 20_000_000);

        if (image is null)
        {
            _output.WriteLine("NOTE: no jpg/png in the root; the thumbnail check was not exercised.");
        }
        else
        {
            var bytes = await operations.GetThumbnailAsync(image);
            Assert.NotNull(bytes);
            _output.WriteLine($"thumbnail: {bytes.Length} bytes, starts {bytes[0]:X2} {bytes[1]:X2} (JPEG is FF D8)");
            Assert.Equal([0xFF, 0xD8], bytes[..2]);
        }

        var other = root.FirstOrDefault(i => !i.IsFolder && Path.GetExtension(i.Name).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            Assert.Null(await operations.GetThumbnailAsync(other));
        }
    }

    [DropboxIntegrationFact]
    public async Task StorageUsage_ReportsUsedAndATotal()
    {
        var (operations, _, _, _) = Open();

        var usage = await operations.GetStorageUsageAsync();

        _output.WriteLine($"used > 0: {usage.UsedBytes > 0}; total reported: {usage.TotalBytes is not null}");
        Assert.True(usage.UsedBytes >= 0);
        Assert.True(usage.TotalBytes is null or > 0);
    }
}
