using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Tests.Fakes;
using Xunit;

namespace MyPersonalDrive.Tests.Services.Providers.Dropbox;

/// <summary>
/// <see cref="DropboxAuthenticator"/> without a real browser or Dropbox: PKCE, the authorize URL, the whole
/// sign-in against a fake token endpoint (the test plays the browser by calling the loopback listener itself),
/// refresh, revoke, and the timeout and port-in-use failures. The token-endpoint bodies follow Dropbox's OAuth
/// guide and are <b>unverified against a live account</b> until L1 records them (docs/PLAN-CLOUD-PROVIDERS.md §9.1).
/// </summary>
public class DropboxAuthenticatorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.DropboxAuthenticator").FullName;
    private readonly FakeHttpMessageHandler _handler = new();
    private readonly FakeTimeProvider _clock = new(Now);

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

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private DropboxTokenStore Store => new(_tempDir);

    private DropboxAuthenticator Build(string appKey = "app-key", int? port = null, TimeSpan? timeout = null, Action<string>? openBrowser = null)
        => new(appKey, Store, new HttpClient(_handler), _clock, port ?? FreePort(), timeout, openBrowser ?? (_ => { }));

    private DropboxAuthenticator SignedIn(DateTimeOffset expiresAt, string refreshToken = "refresh-token", string? label = "me@example.com")
    {
        Store.Save(new StoredDropboxToken { AccessToken = "initial-token", RefreshToken = refreshToken, ExpiresAt = expiresAt, AccountLabel = label });
        return Build();
    }

    private static string TokenJson(string access = "new-access", string? refresh = "new-refresh", int expiresIn = 14400)
        => refresh is null
            ? $$"""{"access_token":"{{access}}","token_type":"bearer","expires_in":{{expiresIn}},"scope":"account_info.read"}"""
            : $$"""{"access_token":"{{access}}","token_type":"bearer","expires_in":{{expiresIn}},"refresh_token":"{{refresh}}","scope":"account_info.read","account_id":"dbid:AAH4f99T0taONIb"}""";

    // ---- PKCE ----

    [Fact]
    public void GeneratePkceVerifier_IsWithinThePkceLengthRequirement_AndUrlSafe()
    {
        var verifier = DropboxAuthenticator.GeneratePkceVerifier();

        Assert.InRange(verifier.Length, 43, 128);
        Assert.DoesNotContain('+', verifier);
        Assert.DoesNotContain('/', verifier);
        Assert.DoesNotContain('=', verifier);
    }

    [Fact]
    public void GeneratePkceVerifier_IsDifferentEachTime()
        => Assert.NotEqual(DropboxAuthenticator.GeneratePkceVerifier(), DropboxAuthenticator.GeneratePkceVerifier());

    [Fact]
    public void ComputePkceChallenge_IsTheBase64UrlSha256OfTheVerifier()
    {
        // RFC 7636 appendix B's own example pair.
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", DropboxAuthenticator.ComputePkceChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));

        const string Verifier = "a-fixed-test-verifier-string-for-this-assertion-1234567890";
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(expected, DropboxAuthenticator.ComputePkceChallenge(Verifier));
    }

    // ---- the whole sign-in ----

    /// <summary>Starts a sign-in, then plays the browser: reads the state out of the authorize URL and calls the redirect with it.</summary>
    private async Task<(Task SignIn, Uri Authorize, List<ProviderActivity> Activity)> StartSignInAsync(DropboxAuthenticator authenticator, string? redirectQuery = null)
    {
        var activity = new List<ProviderActivity>();
        authenticator.Activity += (_, e) => activity.Add(e);
        var urlSeen = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        authenticator.Activity += (_, e) =>
        {
            if (e.Text is not null && e.Text.StartsWith("https://www.dropbox.com/oauth2/authorize", StringComparison.Ordinal))
            {
                urlSeen.TrySetResult(new Uri(e.Text));
            }
        };

        var signIn = authenticator.AuthenticateAsync();
        var authorize = await urlSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var state = HttpUtility.ParseQueryString(authorize.Query)["state"]!;
        var redirect = new Uri(HttpUtility.ParseQueryString(authorize.Query)["redirect_uri"]!);
        var query = redirectQuery?.Replace("{state}", state, StringComparison.Ordinal) ?? $"code=the-auth-code&state={state}";
        using var browser = new HttpClient();
        using var _ = await browser.GetAsync($"{redirect.GetLeftPart(UriPartial.Authority)}/?{query}");

        return (signIn, authorize, activity);
    }

    [Fact]
    public async Task AuthenticateAsync_RunsTheWholeFlow_AndSavesTheTokenWithTheAccountEmail()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson()));
        _handler.When(HttpMethod.Post, "users/get_current_account", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"account_id":"dbid:AAH4f99T0taONIb","email":"me@example.com"}"""));
        var authenticator = Build();

        var (signIn, _, activity) = await StartSignInAsync(authenticator);
        await signIn.WaitAsync(TimeSpan.FromSeconds(10));

        var saved = Store.Load()!;
        Assert.Equal("new-access", saved.AccessToken);
        Assert.Equal("new-refresh", saved.RefreshToken);
        Assert.Equal(Now.AddSeconds(14400), saved.ExpiresAt);
        Assert.Equal("me@example.com", saved.AccountLabel);
        Assert.Equal("me@example.com", authenticator.AccountLabel);
        Assert.False(activity[^1].IsError);
    }

    [Fact]
    public async Task TheAuthorizeUrl_AsksForPkceOfflineAccessTheScopesAndTheFixedRedirect()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson()));
        var authenticator = Build(appKey: "my-app-key", port: 53999);

        var (signIn, authorize, _) = await StartSignInAsync(authenticator);
        await signIn.WaitAsync(TimeSpan.FromSeconds(10));
        var query = HttpUtility.ParseQueryString(authorize.Query);

        Assert.Equal("https://www.dropbox.com/oauth2/authorize", authorize.GetLeftPart(UriPartial.Path));
        Assert.Equal("my-app-key", query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("offline", query["token_access_type"]);
        Assert.Equal(DropboxAuthenticator.Scopes, query["scope"]);
        Assert.Equal("http://127.0.0.1:53999/", query["redirect_uri"]);
        Assert.InRange(query["code_challenge"]!.Length, 43, 128);
        Assert.False(string.IsNullOrEmpty(query["state"]));
    }

    [Fact]
    public async Task TheCodeExchange_SendsTheVerifierThatMatchesTheChallenge_AndNoClientSecret()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson()));
        var authenticator = Build(appKey: "my-app-key");

        var (signIn, authorize, _) = await StartSignInAsync(authenticator);
        await signIn.WaitAsync(TimeSpan.FromSeconds(10));

        var exchange = Assert.Single(_handler.Requests, r => r.Url.Contains("oauth2/token", StringComparison.Ordinal));
        var form = HttpUtility.ParseQueryString(exchange.Body!);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal("the-auth-code", form["code"]);
        Assert.Equal("my-app-key", form["client_id"]);
        Assert.Equal(HttpUtility.ParseQueryString(authorize.Query)["redirect_uri"], form["redirect_uri"]);
        Assert.Equal(HttpUtility.ParseQueryString(authorize.Query)["code_challenge"], DropboxAuthenticator.ComputePkceChallenge(form["code_verifier"]!));
        Assert.Null(form["client_secret"]);
    }

    [Fact]
    public async Task AFailedAccountLookup_DoesNotFailTheSignIn()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson()));
        _handler.When(HttpMethod.Post, "users/get_current_account", _ => FakeHttpMessageHandler.Json(HttpStatusCode.BadRequest, "Error in call to API function"));
        var authenticator = Build();

        var (signIn, _, _) = await StartSignInAsync(authenticator);
        await signIn.WaitAsync(TimeSpan.FromSeconds(10));

        var saved = Store.Load()!;
        Assert.Equal("new-access", saved.AccessToken);
        Assert.Null(saved.AccountLabel);
    }

    [Fact]
    public async Task ARedirectWithTheWrongState_IsRefused_AndSavesNothing()
    {
        var authenticator = Build();

        var (signIn, _, activity) = await StartSignInAsync(authenticator, redirectQuery: "code=stolen&state=not-the-state");
        var ex = await Assert.ThrowsAsync<DriveException>(() => signIn.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Null(Store.Load());
        Assert.Empty(_handler.Requests);
        Assert.True(activity[^1].IsError);
    }

    [Fact]
    public async Task TheUserDenyingAccess_IsReportedWithDropboxsDescription()
    {
        var authenticator = Build();

        var (signIn, _, _) = await StartSignInAsync(authenticator, redirectQuery: "error=access_denied&error_description=The+user+denied+access&state={state}");
        var ex = await Assert.ThrowsAsync<DriveException>(() => signIn.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("The user denied access", ex.Message);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task ATokenEndpointError_FailsTheSignInWithItsDescription()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"code has expired"}"""));
        var authenticator = Build();

        var (signIn, _, _) = await StartSignInAsync(authenticator);
        var ex = await Assert.ThrowsAsync<DriveException>(() => signIn.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Contains("code has expired", ex.Message);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task NoBrowserComingBack_TimesOutWithItsOwnMessage_InsteadOfWaitingForever()
    {
        var authenticator = Build(timeout: TimeSpan.FromMilliseconds(300));

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.AuthenticateAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(DriveErrorKind.Timeout, ex.Kind);
        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task TheCallersOwnCancellation_IsNotReportedAsATimeout()
    {
        var authenticator = Build(timeout: TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authenticator.AuthenticateAsync(cts.Token));
    }

    [Fact]
    public async Task ATakenRedirectPort_IsAClearError_NotAHang()
    {
        var port = FreePort();
        using var occupier = new HttpListener();
        occupier.Prefixes.Add($"http://127.0.0.1:{port}/");
        occupier.Start();
        var authenticator = Build(port: port);

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.AuthenticateAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message);
        Assert.Contains("Another program is using it", ex.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task WithoutAnAppKey_SignInStopsBeforeOpeningAnything()
    {
        var opened = false;
        var authenticator = Build(appKey: " ", openBrowser: _ => opened = true);

        var ex = await Assert.ThrowsAsync<LocalizedInvalidOperationException>(() => authenticator.AuthenticateAsync());

        Assert.Contains("app key", ex.Message);
        Assert.False(opened);
    }

    [Fact]
    public void TheDefaultRedirect_IsTheFixedPortTheAppConsoleRegisters()
    {
        Assert.Equal(53682, DropboxAuthenticator.RedirectPort);
        Assert.Equal("http://127.0.0.1:53682/", new DropboxAuthenticator("k", Store).RedirectUri);
    }

    // ---- tokens: reuse, refresh, force ----

    [Fact]
    public async Task GetValidAccessTokenAsync_WithATokenFarFromExpiry_ReturnsItWithoutTheNetwork()
    {
        var authenticator = SignedIn(Now.AddHours(1));

        Assert.Equal("initial-token", await authenticator.GetValidAccessTokenAsync());
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public async Task GetValidAccessTokenAsync_RefreshesInsideTheFiveMinuteMargin_AndNotOutsideIt(int minutesLeft, bool refreshes)
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("refreshed", refresh: null)));
        var authenticator = SignedIn(Now.AddMinutes(minutesLeft));

        var token = await authenticator.GetValidAccessTokenAsync();

        Assert.Equal(refreshes ? "refreshed" : "initial-token", token);
    }

    [Fact]
    public async Task TheRefresh_SendsTheRefreshTokenAndTheAppKeyAndNoSecret()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("refreshed", refresh: null)));
        var authenticator = SignedIn(Now.AddMinutes(1));

        await authenticator.GetValidAccessTokenAsync();

        var form = HttpUtility.ParseQueryString(Assert.Single(_handler.Requests).Body!);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("refresh-token", form["refresh_token"]);
        Assert.Equal("app-key", form["client_id"]);
        Assert.Null(form["client_secret"]);
    }

    [Fact]
    public async Task ARefreshResponseWithoutARefreshToken_KeepsTheOldOne_AndTheNewExpiry()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("refreshed", refresh: null, expiresIn: 3600)));
        var authenticator = SignedIn(Now.AddMinutes(1));

        await authenticator.GetValidAccessTokenAsync();

        var saved = Store.Load()!;
        Assert.Equal("refresh-token", saved.RefreshToken);
        Assert.Equal(Now.AddSeconds(3600), saved.ExpiresAt);
        Assert.Equal("me@example.com", saved.AccountLabel);
    }

    [Fact]
    public async Task TheRefresh_FetchesTheAccountLabelOnlyWhenNoneIsStored()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("refreshed", refresh: null)));
        _handler.When(HttpMethod.Post, "users/get_current_account", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"account_id":"dbid:x","email":"found@example.com"}"""));
        var authenticator = SignedIn(Now.AddMinutes(1), label: null);

        await authenticator.GetValidAccessTokenAsync();

        Assert.Equal("found@example.com", Store.Load()!.AccountLabel);
    }

    [Fact]
    public async Task ForceRefreshAsync_RefreshesWhateverTheCachedExpiry()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("forced", refresh: null)));
        var authenticator = SignedIn(Now.AddHours(1));

        Assert.Equal("forced", await authenticator.ForceRefreshAsync());
    }

    [Fact]
    public async Task TwoCallersRefreshingTogether_SpendTheRefreshTokenOnce()
    {
        var calls = 0;
        _handler.When(HttpMethod.Post, "oauth2/token", _ =>
        {
            Interlocked.Increment(ref calls);
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, TokenJson("refreshed", refresh: null));
        });
        var authenticator = SignedIn(Now.AddMinutes(1));

        var tokens = await Task.WhenAll(authenticator.GetValidAccessTokenAsync(), authenticator.GetValidAccessTokenAsync());

        Assert.All(tokens, t => Assert.Equal("refreshed", t));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_WithNoSession_ThrowsNotAuthenticated()
    {
        var ex = await Assert.ThrowsAsync<DriveException>(() => Build().GetValidAccessTokenAsync());

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
    }

    [Fact]
    public async Task WithNoRefreshToken_ItThrowsWithoutCallingTheNetwork()
    {
        var authenticator = SignedIn(Now.AddMinutes(1), refreshToken: string.Empty);

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.GetValidAccessTokenAsync());

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ARevokedRefreshToken_ThrowsNotAuthenticatedWithTheDescription()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"refresh token is invalid or revoked"}"""));
        var authenticator = SignedIn(Now.AddMinutes(1));

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.GetValidAccessTokenAsync());

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Contains("invalid or revoked", ex.Message);
    }

    [Fact]
    public async Task ANetworkFailureDuringRefresh_IsNotAuthenticatedWithTheReason()
    {
        _handler.When(_ => true, _ => throw new HttpRequestException("name resolution failed"));
        var authenticator = SignedIn(Now.AddMinutes(1));

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.GetValidAccessTokenAsync());

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
        Assert.Contains("name resolution failed", ex.Message);
    }

    [Fact]
    public async Task AnUnreadableTokenResponse_IsNotAuthenticated()
    {
        _handler.When(HttpMethod.Post, "oauth2/token", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "<html>not json</html>"));
        var authenticator = SignedIn(Now.AddMinutes(1));

        var ex = await Assert.ThrowsAsync<DriveException>(() => authenticator.GetValidAccessTokenAsync());

        Assert.Equal(DriveErrorKind.NotAuthenticated, ex.Kind);
    }

    // ---- sign-out ----

    [Fact]
    public async Task LogoutAsync_RevokesTheTokenThenDeletesTheSession()
    {
        _handler.When(HttpMethod.Post, "auth/token/revoke", _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "null"));
        var authenticator = SignedIn(Now.AddHours(1));

        await authenticator.LogoutAsync();

        var revoke = Assert.Single(_handler.Requests);
        Assert.Contains("api.dropboxapi.com/2/auth/token/revoke", revoke.Url);
        Assert.Equal("Bearer initial-token", revoke.AuthorizationHeader);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task LogoutAsync_StillSignsOut_WhenTheRevokeFails()
    {
        _handler.When(_ => true, _ => throw new HttpRequestException("offline"));
        var authenticator = SignedIn(Now.AddHours(1));

        await authenticator.LogoutAsync();

        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task LogoutAsync_StillSignsOut_WhenDropboxRefusesTheRevoke()
    {
        _handler.When(HttpMethod.Post, "auth/token/revoke", _ => FakeHttpMessageHandler.Json(HttpStatusCode.Unauthorized, """{"error_summary":"expired_access_token/.."}"""));
        var authenticator = SignedIn(Now.AddHours(-1));

        await authenticator.LogoutAsync();

        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task LogoutAsync_WithNoSession_DoesNothingAndDoesNotThrow()
    {
        await Build().LogoutAsync();

        Assert.Empty(_handler.Requests);
    }
}
