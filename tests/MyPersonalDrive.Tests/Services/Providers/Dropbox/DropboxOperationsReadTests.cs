using System.Net;
using System.Text.Json;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// The read side of <see cref="DropboxOperations"/> against a fake transport: which host and endpoint each call uses,
/// what goes in the body or in <c>Dropbox-API-Arg</c>, and how a reply becomes a <see cref="DriveItem"/>
/// (docs/PLAN-CLOUD-PROVIDERS.md §9.5). The listing bodies follow Dropbox's spec examples and are replaced by a real
/// capture's shape where Appendix A3 records one.
/// </summary>
public class DropboxOperationsReadTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxOperationsRead").FullName;
    private readonly string _downloads;
    private readonly FakeHttpMessageHandler _resource = new();

    public DropboxOperationsReadTests()
    {
        _downloads = Path.Combine(_tempDir, "downloads");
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

    private DropboxOperations Build(int pageSize = DropboxOperations.MaxListPageSize)
    {
        var store = new DropboxTokenStore(Path.Combine(_tempDir, "token"));
        store.Save(new StoredDropboxToken { AccessToken = "token", RefreshToken = "refresh", ExpiresAt = Now.AddHours(1), AccountLabel = "me@example.com" });
        var authenticator = new DropboxAuthenticator("app-key", store, new HttpClient(new FakeHttpMessageHandler()), new FakeTimeProvider(Now));
        return new DropboxOperations(new DropboxHttpClient(authenticator, new HttpClient(_resource)), pageSize);
    }

    private static string File_(string name, long size = 10, string id = "id:f1", string? hash = "abc123", string modified = "2015-05-12T15:50:38Z", bool? downloadable = true)
        => $$"""{ ".tag": "file", "name": "{{name}}", "id": "{{id}}", "client_modified": "{{modified}}", "server_modified": "2020-01-01T00:00:00Z", "size": {{size}}{{(hash is null ? string.Empty : $", \"content_hash\": \"{hash}\"")}}{{(downloadable is null ? string.Empty : $", \"is_downloadable\": {downloadable.ToString()!.ToLowerInvariant()}")}} }""";

    private static string Folder(string name, string id = "id:d1", bool shared = false)
        => $$"""{ ".tag": "folder", "name": "{{name}}", "id": "{{id}}"{{(shared ? ", \"sharing_info\": { \"read_only\": false, \"traverse_only\": false, \"no_access\": false }" : string.Empty)}} }""";

    private static string Page(string entries, bool hasMore = false, string cursor = "CURSOR1")
        => $$"""{ "entries": [{{entries}}], "cursor": "{{cursor}}", "has_more": {{hasMore.ToString().ToLowerInvariant()}} }""";

    // ---- listing ----

    [Fact]
    public async Task ListFolder_AtTheRoot_SendsTheEmptyStringRoot_ToTheApiHost()
    {
        string? body = null;
        _resource.When(HttpMethod.Post, "api.dropboxapi.com/2/files/list_folder", request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("a.txt")));
        });

        await Build().ListFolderAsync("/");

        using var document = JsonDocument.Parse(body!);
        Assert.Equal("", document.RootElement.GetProperty("path").GetString());
        Assert.False(document.RootElement.GetProperty("recursive").GetBoolean());
        Assert.Equal(2000, document.RootElement.GetProperty("limit").GetInt32());
        Assert.True(document.RootElement.GetProperty("include_non_downloadable_files").GetBoolean());
        Assert.Equal("Bearer token", Assert.Single(_resource.Requests).AuthorizationHeader);
    }

    [Fact]
    public async Task ListFolder_BelowTheRoot_SendsThePath_AndBuildsEachItemsPathFromIt()
    {
        string? body = null;
        _resource.When(HttpMethod.Post, "files/list_folder", request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page($"{File_("a.txt")},{Folder("Sub")}"));
        });

        var items = await Build().ListFolderAsync("/Documents");

        Assert.Equal("/Documents", JsonDocument.Parse(body!).RootElement.GetProperty("path").GetString());
        Assert.Equal(["/Documents/a.txt", "/Documents/Sub"], items.Select(i => i.Path));
    }

    [Fact]
    public async Task ListFolder_AtTheRoot_BuildsPathsWithASingleLeadingSlash()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("a.txt"))));

        var items = await Build().ListFolderAsync("/");

        Assert.Equal("/a.txt", Assert.Single(items).Path);
    }

    [Fact]
    public async Task ListFolder_DrainsHasMore_ThroughThreePages_WithTheCursor()
    {
        var bodies = new List<string>();
        _resource.When(HttpMethod.Post, "files/list_folder/continue", request =>
        {
            var cursor = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.GetProperty("cursor").GetString();
            bodies.Add(cursor!);
            return cursor == "C1"
                ? FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("b.txt", id: "id:2"), hasMore: true, cursor: "C2"))
                : FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("c.txt", id: "id:3"), hasMore: false, cursor: "C3"));
        });
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("a.txt", id: "id:1"), hasMore: true, cursor: "C1")));

        var items = await Build(pageSize: 1).ListFolderAsync("/");

        Assert.Equal(["/a.txt", "/b.txt", "/c.txt"], items.Select(i => i.Path));
        Assert.Equal(["C1", "C2"], bodies);
        Assert.Equal(3, _resource.Requests.Count);
    }

    [Fact]
    public async Task ListFolder_AsksForTheSmallerPageWhenGivenOne()
    {
        string? body = null;
        _resource.When(HttpMethod.Post, "files/list_folder", request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(string.Empty));
        });

        await Build(pageSize: 2).ListFolderAsync("/");

        Assert.Equal(2, JsonDocument.Parse(body!).RootElement.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task ListFolder_OfAnEmptyFolder_IsAnEmptyList()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(string.Empty)));

        Assert.Empty(await Build().ListFolderAsync("/Empty"));
    }

    [Fact]
    public async Task AFile_MapsItsIdSizeHashAndTheClientsModifiedTime_NotTheServers()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(File_("report.pdf", size: 4096, id: "id:abc", hash: "deadbeef", modified: "2015-05-12T15:50:38Z"))));

        var item = Assert.Single(await Build().ListFolderAsync("/"));

        Assert.False(item.IsFolder);
        Assert.Equal("report.pdf", item.Name);
        Assert.Equal(4096, item.Size);
        Assert.Equal("id:abc", item.NodeId);
        Assert.Equal("deadbeef", item.ContentHash);
        Assert.Equal(new DateTimeOffset(2015, 5, 12, 15, 50, 38, TimeSpan.Zero), item.ModifiedAt);
        Assert.False(item.IsRemoteOnlyDocument);
        Assert.False(item.IsShared);
    }

    [Fact]
    public async Task AFolder_HasNoSizeHashOrTime_AndSharingInfoMarksItShared()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page($"{Folder("Team", shared: true)},{Folder("Mine", id: "id:d2")}")));

        var items = await Build().ListFolderAsync("/");

        var team = items[0];
        Assert.True(team.IsFolder);
        Assert.Null(team.Size);
        Assert.Null(team.ModifiedAt);
        Assert.Null(team.ContentHash);
        Assert.True(team.IsShared);
        Assert.False(items[1].IsShared);
    }

    [Fact]
    public async Task ACloudDocument_ThatIsNotDownloadable_IsFlaggedRemoteOnly()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page($"{File_("plan.paper", size: 0, hash: null, downloadable: false)},{File_("a.txt", downloadable: null)}")));

        var items = await Build().ListFolderAsync("/");

        Assert.True(items[0].IsRemoteOnlyDocument);
        Assert.Null(items[0].ContentHash);
        Assert.False(items[1].IsRemoteOnlyDocument); // no is_downloadable at all: an ordinary file
    }

    [Fact]
    public async Task AFileWithoutAClientTime_FallsBackToTheServerTime()
    {
        const string Entry = """{ ".tag": "file", "name": "a", "id": "id:1", "server_modified": "2020-01-01T00:00:00Z", "size": 1 }""";
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(Entry)));

        var item = Assert.Single(await Build().ListFolderAsync("/"));

        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), item.ModifiedAt);
    }

    [Fact]
    public async Task DeletedEntriesAndUnknownKinds_AreIgnored()
    {
        const string Deleted = """{ ".tag": "deleted", "name": "gone", "id": "id:9" }""";
        const string Future = """{ ".tag": "something_new", "name": "x", "id": "id:8" }""";
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page($"{Deleted},{File_("a.txt")},{Future}")));

        Assert.Equal("a.txt", Assert.Single(await Build().ListFolderAsync("/")).Name);
    }

    [Fact]
    public async Task APathDisplayWithTheWrongCase_IsNotUsedToBuildThePath()
    {
        const string Entry = """{ ".tag": "file", "name": "Real.txt", "id": "id:1", "path_display": "/documents/REAL.TXT", "path_lower": "/documents/real.txt", "size": 1 }""";
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, Page(Entry)));

        Assert.Equal("/Documents/Real.txt", Assert.Single(await Build().ListFolderAsync("/Documents")).Path);
    }

    [Fact]
    public async Task ListFolder_OfAMissingFolder_IsNotFound()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().ListFolderAsync("/gone"));

        Assert.Equal(DriveErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public async Task AnUnreadableReply_IsAnUnknownDriveError_NotAJsonException()
    {
        _resource.When(HttpMethod.Post, "files/list_folder", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "<html>nope</html>"));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().ListFolderAsync("/"));

        Assert.Equal(DriveErrorKind.Unknown, ex.Kind);
    }

    // ---- download ----

    [Fact]
    public async Task Download_PostsToTheContentHost_WithThePathInTheArgHeader_AndWritesTheFile()
    {
        string? arg = null;
        _resource.When(HttpMethod.Post, "content.dropboxapi.com/2/files/download", request =>
        {
            arg = request.Headers.GetValues("Dropbox-API-Arg").Single();
            Assert.Null(request.Content);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
        });

        await Build().DownloadFileAsync("/Documents/data.bin", _downloads);

        Assert.Equal("/Documents/data.bin", JsonDocument.Parse(arg!).RootElement.GetProperty("path").GetString());
        Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(Path.Combine(_downloads, "data.bin")));
    }

    [Fact]
    public async Task Download_OfANonAsciiName_EscapesTheHeader_AndKeepsTheLocalName()
    {
        string? arg = null;
        _resource.When(HttpMethod.Post, "files/download", request =>
        {
            arg = request.Headers.GetValues("Dropbox-API-Arg").Single();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) };
        });

        await Build().DownloadFileAsync("/Café ☕.txt", _downloads);

        Assert.All(arg!, c => Assert.True(c <= '~'));
        Assert.True(File.Exists(Path.Combine(_downloads, "Café ☕.txt")));
    }

    [Fact]
    public async Task Download_FromTheRoot_SendsTheRootRelativePath()
    {
        string? arg = null;
        _resource.When(HttpMethod.Post, "files/download", request =>
        {
            arg = request.Headers.GetValues("Dropbox-API-Arg").Single();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        });

        await Build().DownloadFileAsync("/top.txt", _downloads);

        Assert.Equal("/top.txt", JsonDocument.Parse(arg!).RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public async Task Download_ReplacesAnExistingFile_AndLeavesNoPartFileBehind()
    {
        Directory.CreateDirectory(_downloads);
        await File.WriteAllBytesAsync(Path.Combine(_downloads, "a.bin"), [9, 9, 9, 9, 9, 9]);
        _resource.When(HttpMethod.Post, "files/download", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });

        await Build().DownloadFileAsync("/a.bin", _downloads);

        Assert.Equal([1, 2], await File.ReadAllBytesAsync(Path.Combine(_downloads, "a.bin")));
        Assert.Equal([Path.Combine(_downloads, "a.bin")], Directory.GetFiles(_downloads));
    }

    [Fact]
    public async Task Download_OfAMissingFile_ThrowsNotFound_AndCreatesNothing()
    {
        _resource.When(HttpMethod.Post, "files/download", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}"""));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().DownloadFileAsync("/gone.txt", _downloads));

        Assert.Equal(DriveErrorKind.NotFound, ex.Kind);
        Assert.False(File.Exists(Path.Combine(_downloads, "gone.txt")));
        Assert.Empty(Directory.Exists(_downloads) ? Directory.GetFiles(_downloads) : []);
    }

    [Fact]
    public async Task Download_ThatDropsHalfWay_IsANetworkError_AndLeavesNeitherAPartFileNorADamagedTarget()
    {
        Directory.CreateDirectory(_downloads);
        await File.WriteAllBytesAsync(Path.Combine(_downloads, "a.bin"), [7, 7]);
        _resource.When(HttpMethod.Post, "files/download", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FailingStream()) });

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().DownloadFileAsync("/a.bin", _downloads));

        Assert.Equal(DriveErrorKind.Network, ex.Kind);

        Assert.Equal([7, 7], await File.ReadAllBytesAsync(Path.Combine(_downloads, "a.bin"))); // the old file survives
        Assert.Equal([Path.Combine(_downloads, "a.bin")], Directory.GetFiles(_downloads));
    }

    private sealed class FailingStream : Stream
    {
        private int _reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_reads++ == 0)
            {
                buffer[offset] = 1;
                return 1;
            }

            throw new IOException("connection reset");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- storage usage ----

    [Theory]
    [InlineData("""{"used":314159265,"allocation":{".tag":"individual","allocated":10000000000}}""", 314159265L, 10000000000L)]
    [InlineData("""{"used":5,"allocation":{".tag":"team","used":100,"allocated":2000,"user_within_team_space_allocated":0}}""", 5L, 2000L)]
    [InlineData("""{"used":7,"allocation":{".tag":"individual","allocated":0}}""", 7L, null)]
    [InlineData("""{"used":9}""", 9L, null)]
    public async Task StorageUsage_ReadsUsedAndTheTotalWhenThereIsOne(string json, long used, long? total)
    {
        _resource.When(HttpMethod.Post, "api.dropboxapi.com/2/users/get_space_usage", request =>
        {
            Assert.Null(request.Content); // a no-argument call sends no body and no Content-Type (A3 #4)
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, json);
        });

        var usage = await Build().GetStorageUsageAsync();

        Assert.Equal(used, usage.UsedBytes);
        Assert.Equal(total, usage.TotalBytes);
    }

    // ---- thumbnails ----

    private static DriveItem Image(string name = "photo.jpg", long? size = 100_000, bool folder = false)
        => new($"/Photos/{name}", name, folder, size);

    [Fact]
    public async Task Thumbnail_AsksTheContentHostForAJpegAtTheRightSize_AndReturnsTheBytes()
    {
        string? arg = null;
        _resource.When(HttpMethod.Post, "content.dropboxapi.com/2/files/get_thumbnail_v2", request =>
        {
            arg = request.Headers.GetValues("Dropbox-API-Arg").Single();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF]) };
        });

        var bytes = await Build().GetThumbnailAsync(Image());

        Assert.Equal([0xFF, 0xD8, 0xFF], bytes);
        using var document = JsonDocument.Parse(arg!);
        var root = document.RootElement;
        Assert.Equal("path", root.GetProperty("resource").GetProperty(".tag").GetString());
        Assert.Equal("/Photos/photo.jpg", root.GetProperty("resource").GetProperty("path").GetString());
        Assert.Equal("jpeg", root.GetProperty("format").GetString());
        Assert.Equal("w640h480", root.GetProperty("size").GetString());
        Assert.Equal("bestfit", root.GetProperty("mode").GetString());
    }

    [Theory]
    [InlineData("a.jpg")]
    [InlineData("a.JPEG")]
    [InlineData("a.png")]
    [InlineData("a.tiff")]
    [InlineData("a.tif")]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.ppm")]
    [InlineData("a.bmp")]
    public async Task Thumbnail_IsRequestedForEverySupportedImageType(string name)
    {
        _resource.When(HttpMethod.Post, "get_thumbnail_v2", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });

        Assert.NotNull(await Build().GetThumbnailAsync(Image(name)));
    }

    [Theory]
    [InlineData("doc.pdf", 1000L, false)]
    [InlineData("notes.txt", 1000L, false)]
    [InlineData("noextension", 1000L, false)]
    [InlineData("huge.jpg", 20_000_000L, false)]
    [InlineData("photo.jpg", 20_000_001L, false)]
    [InlineData("Photos", 0L, true)]
    public async Task Thumbnail_IsNotRequested_ForAnUnsupportedTypeATooBigFileOrAFolder(string name, long size, bool folder)
    {
        var bytes = await Build().GetThumbnailAsync(Image(name, size, folder));

        Assert.Null(bytes);
        Assert.Empty(_resource.Requests);
    }

    [Fact]
    public async Task Thumbnail_JustUnderTheCeiling_IsRequested()
    {
        _resource.When(HttpMethod.Post, "get_thumbnail_v2", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });

        Assert.NotNull(await Build().GetThumbnailAsync(Image(size: 19_999_999)));
    }

    [Fact]
    public async Task Thumbnail_WhenDropboxSays409_IsNullNotAFailure()
    {
        _resource.When(HttpMethod.Post, "get_thumbnail_v2", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"error_summary":"unsupported_image/..","error":{".tag":"unsupported_image"}}"""));

        Assert.Null(await Build().GetThumbnailAsync(Image()));
    }

    [Fact]
    public async Task Thumbnail_WhenTheNetworkFails_StillThrows()
    {
        _resource.When(_ => true, _ => throw new HttpRequestException("offline"));

        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().GetThumbnailAsync(Image()));

        Assert.Equal(DriveErrorKind.Network, ex.Kind);
    }

    [Fact]
    public async Task Thumbnail_OfAnItemWithNoKnownSize_IsStillRequested()
    {
        _resource.When(HttpMethod.Post, "get_thumbnail_v2", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });

        Assert.NotNull(await Build().GetThumbnailAsync(Image(size: null)));
    }
}
