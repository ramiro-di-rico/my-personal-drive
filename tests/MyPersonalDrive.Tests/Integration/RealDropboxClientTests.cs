using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using Xunit;
using Xunit.Abstractions;

namespace MyPersonalDrive.Tests.Integration;

/// <summary>
/// P11.6's live checks (docs/PLAN-CLOUD-PROVIDERS.md): <see cref="DropboxHttpClient"/> against the real API, using the token
/// that <see cref="RealDropboxAuthTests"/> stored. Everything here only reads: <c>get_space_usage</c>, and a deliberately
/// bad token to see Dropbox's own 401. The token on disk is left valid at the end of every test.
/// </summary>
public sealed class RealDropboxClientTests
{
    private readonly ITestOutputHelper _output;

    public RealDropboxClientTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private (DropboxTokenStore Store, DropboxHttpClient Client, HttpClient Http) Open()
    {
        var appKey = Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.AppKeyEnvironmentVariable)!;
        var store = new DropboxTokenStore(Environment.GetEnvironmentVariable(DropboxIntegrationFactAttribute.TokenDirectoryEnvironmentVariable)!);
        Assert.True(store.Load() is not null, "No stored token: run RealDropboxAuthTests first (it needs the browser).");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var client = new DropboxHttpClient(new DropboxAuthenticator(appKey, store, http), http);
        client.Activity += (_, a) => _output.WriteLine($"  [{a.Kind}] {a.Label}{(a.ExitCode is { } code ? $" -> {code}" : string.Empty)}");
        return (store, client, http);
    }

    private static async Task<DropboxSpaceUsage> SpaceUsageAsync(DropboxHttpClient client)
    {
        using var response = await client.SendAsync("POST users/get_space_usage", () => DropboxHttpClient.CreateRpc("users/get_space_usage"));
        return JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(), AppJsonContext.Default.DropboxSpaceUsage)!;
    }

    [DropboxIntegrationFact]
    public async Task AnExpiredToken_IsRefreshedThroughTheClient_AndTheRealCallSucceeds()
    {
        var (store, client, _) = Open();
        var before = store.Load()!;
        store.Save(new StoredDropboxToken { AccessToken = before.AccessToken, RefreshToken = before.RefreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1), AccountLabel = before.AccountLabel });

        var usage = await SpaceUsageAsync(client);

        var after = store.Load()!;
        Assert.NotEqual(before.AccessToken, after.AccessToken);
        Assert.True(after.ExpiresAt > DateTimeOffset.UtcNow.AddHours(3));
        Assert.True(usage.Used >= 0);
        _output.WriteLine($"get_space_usage: allocation tag = {usage.Allocation?.Tag ?? "(none)"}, allocated present = {usage.Allocation?.Allocated is not null}");
    }

    [DropboxIntegrationFact]
    public async Task ABadAccessToken_Gets401_ThenOneRefreshAndOneRetrySucceeds()
    {
        var (store, client, http) = Open();
        var before = store.Load()!;
        store.Save(new StoredDropboxToken { AccessToken = "not-a-real-token", RefreshToken = before.RefreshToken, ExpiresAt = DateTimeOffset.UtcNow.AddHours(2), AccountLabel = before.AccountLabel });

        // What Dropbox itself says to a bad token, recorded for the 401 row of §9.7.
        using (var raw = new HttpRequestMessage(HttpMethod.Post, "https://api.dropboxapi.com/2/users/get_space_usage"))
        {
            raw.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-real-token");
            using var rawResponse = await http.SendAsync(raw);
            _output.WriteLine($"raw call with a bad token -> {(int)rawResponse.StatusCode}; body: {await rawResponse.Content.ReadAsStringAsync()}");
            Assert.Equal(HttpStatusCode.Unauthorized, rawResponse.StatusCode);
        }

        var usage = await SpaceUsageAsync(client);

        Assert.True(usage.Used >= 0);
        Assert.NotEqual("not-a-real-token", store.Load()!.AccessToken);
    }

    [DropboxIntegrationFact]
    public async Task NoArgumentRpc_WithNoBody_IsAccepted_AndTheOtherBodyShapesAreRecorded()
    {
        var (store, client, http) = Open();
        await SpaceUsageAsync(client);
        var token = store.Load()!.AccessToken;

        async Task<string> TryAsync(string name, HttpContent? content)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.dropboxapi.com/2/users/get_space_usage") { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            var line = $"{name}: {(int)response.StatusCode}{(response.IsSuccessStatusCode ? string.Empty : " " + (body.Length > 200 ? body[..200] : body))}";
            _output.WriteLine(line);
            return line;
        }

        var noBody = await TryAsync("no body, no content-type", null);
        await TryAsync("body \"null\", content-type application/json", new StringContent("null", Encoding.UTF8, "application/json"));
        await TryAsync("empty body, content-type application/json", new StringContent(string.Empty, Encoding.UTF8, "application/json"));

        Assert.StartsWith("no body, no content-type: 200", noBody);
    }
}
