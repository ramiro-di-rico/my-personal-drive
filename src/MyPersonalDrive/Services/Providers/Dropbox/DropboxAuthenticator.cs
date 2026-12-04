using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// Sign-in/out for Dropbox: authorization code + PKCE (<c>S256</c>) through a loopback listener, with
/// <c>token_access_type=offline</c> so Dropbox returns a refresh token, and no client secret, so the user
/// enters only the public App key (docs/PLAN-CLOUD-PROVIDERS.md §9.1, D1). Mirrors
/// <see cref="OneDrive.GraphAuthenticator"/> and <see cref="GoogleDrive.GoogleDriveAuthenticator"/>, with
/// the 5-minute sign-in timeout Google needed (Appendix A2 #2) from the start.
/// </summary>
/// <remarks>
/// The redirect is a fixed loopback port, <see cref="RedirectPort"/> (decision of 2026-12-04, plan R9):
/// the app console registers <c>http://127.0.0.1:53682/</c> exactly, and a port that is already taken is
/// a clear <see cref="DriveException"/> instead of a hang. Every request shape here is from Dropbox's
/// published spec and <b>unverified against a live account</b> until the L1 sign-in records Appendix A3 #1–#2.
/// </remarks>
public sealed class DropboxAuthenticator : IDriveAuthenticator
{
    /// <summary>The loopback port the app console's redirect URI names. Fixed, because Dropbox may match it exactly.</summary>
    public const int RedirectPort = 53682;

    /// <summary>What the app requests, and what must be ticked on the app console's Permissions tab.</summary>
    public const string Scopes = "account_info.read files.metadata.read files.metadata.write files.content.read files.content.write sharing.write";

    private const string AuthorizeEndpoint = "https://www.dropbox.com/oauth2/authorize";
    private const string TokenEndpoint = "https://api.dropboxapi.com/oauth2/token";
    private const string AccountEndpoint = "https://api.dropboxapi.com/2/users/get_current_account";
    private const string RevokeEndpoint = "https://api.dropboxapi.com/2/auth/token/revoke";

    /// <summary>Refresh this far ahead of the stored expiry, so a request in flight never races an about-to-expire token.</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long <see cref="AuthenticateAsync"/> waits for the browser to redirect back. Without a bound, an
    /// abandoned browser flow left the listener waiting forever, and the caller's <c>IsLoading</c> froze every
    /// other command in the app (Google's live finding, Appendix A2 #2).
    /// </summary>
    private static readonly TimeSpan DefaultSignInTimeout = TimeSpan.FromMinutes(5);

    private readonly string _appKey;
    private readonly DropboxTokenStore _tokenStore;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly int _redirectPort;
    private readonly TimeSpan _signInTimeout;
    private readonly Action<string> _openBrowser;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <param name="appKey">The public App key from the Dropbox app console. Not a secret.</param>
    /// <param name="redirectPort">Only tests pass this: the real app always uses <see cref="RedirectPort"/>.</param>
    /// <param name="signInTimeout">Only tests pass this.</param>
    /// <param name="openBrowser">Only tests pass this, so no real browser is launched.</param>
    public DropboxAuthenticator(
        string appKey,
        DropboxTokenStore tokenStore,
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null,
        int redirectPort = RedirectPort,
        TimeSpan? signInTimeout = null,
        Action<string>? openBrowser = null)
    {
        _appKey = appKey;
        _tokenStore = tokenStore;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _timeProvider = timeProvider ?? TimeProvider.System;
        _redirectPort = redirectPort;
        _signInTimeout = signInTimeout ?? DefaultSignInTimeout;
        _openBrowser = openBrowser ?? TryLaunchBrowser;
    }

    /// <summary>Raises the same <see cref="ProviderActivity"/> shape as the other providers, so the console shows the authorize URL and the sign-in outcome.</summary>
    public event EventHandler<ProviderActivity>? Activity;

    public string? AccountLabel => _tokenStore.Load()?.AccountLabel;

    /// <summary>The redirect URI this authenticator asks Dropbox to use, and the app console must list.</summary>
    internal string RedirectUri => $"http://127.0.0.1:{_redirectPort}/";

    public async Task AuthenticateAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_appKey))
        {
            throw new LocalizedInvalidOperationException(
                "No Dropbox app key is configured.",
                LocalizedText.Of(StringKeys.Error.AuthNoAppKey, "Dropbox"));
        }

        var verifier = GeneratePkceVerifier();
        var challenge = ComputePkceChallenge(verifier);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        using var listener = new HttpListener();
        listener.Prefixes.Add(RedirectUri);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            throw PortInUse(_redirectPort, ex.Message);
        }

        var authorizeUrl = BuildAuthorizeUrl(challenge, state);
        Activity?.Invoke(this, new ProviderActivity(ActivityKind.Started, $"GET {AuthorizeEndpoint}", Text: authorizeUrl, IsError: false, ExitCode: null, Duration: null));

        _openBrowser(authorizeUrl);

        // Bounds the wait to the sign-in timeout, told apart from the caller's own cancellation so a
        // timeout gets its own clear message instead of a bare OperationCanceledException.
        using var timeoutCts = new CancellationTokenSource(_signInTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var code = await WaitForRedirectAsync(listener, state, linkedCts.Token);
            var token = await ExchangeCodeForTokenAsync(code, verifier, cancellationToken);
            var accountLabel = await TryFetchAccountLabelAsync(token.AccessToken, cancellationToken);

            _tokenStore.Save(new StoredDropboxToken
            {
                AccessToken = token.AccessToken,
                RefreshToken = token.RefreshToken ?? string.Empty,
                ExpiresAt = _timeProvider.GetUtcNow().AddSeconds(token.ExpiresIn),
                AccountLabel = accountLabel,
            });

            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, $"GET {AuthorizeEndpoint}", Text: null, IsError: false, ExitCode: 0, Duration: null));
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, $"GET {AuthorizeEndpoint}", Text: null, IsError: true, ExitCode: 1, Duration: null));
            throw SignInTimedOut(_signInTimeout);
        }
        catch
        {
            Activity?.Invoke(this, new ProviderActivity(ActivityKind.Finished, $"GET {AuthorizeEndpoint}", Text: null, IsError: true, ExitCode: 1, Duration: null));
            throw;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Revokes the token at Dropbox, best effort, then deletes the stored session. A revoke that fails still signs the user out here.</summary>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        var stored = _tokenStore.Load();
        if (stored is not null && !string.IsNullOrEmpty(stored.AccessToken))
        {
            await TryRevokeAsync(stored.AccessToken, cancellationToken);
        }

        _tokenStore.Clear();
    }

    /// <summary>
    /// Returns a token good for at least <see cref="RefreshMargin"/>, refreshing first if needed. Throws a
    /// <see cref="DriveException"/> tagged <see cref="DriveErrorKind.NotAuthenticated"/> when there is no
    /// stored token or the refresh itself fails.
    /// </summary>
    public async Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var stored = _tokenStore.Load();
        if (stored is null)
        {
            throw NotAuthenticated("There is no saved Dropbox session.", LocalizedText.Of(StringKeys.Error.AuthNoSession, "Dropbox"));
        }

        if (stored.ExpiresAt - _timeProvider.GetUtcNow() > RefreshMargin)
        {
            return stored.AccessToken;
        }

        return await RefreshAsync(stored, cancellationToken);
    }

    /// <summary>Forces a refresh regardless of cached expiry: the 401-retry-once path in the HTTP client.</summary>
    public async Task<string> ForceRefreshAsync(CancellationToken cancellationToken = default)
    {
        var stored = _tokenStore.Load() ?? throw NotAuthenticated("There is no saved Dropbox session.", LocalizedText.Of(StringKeys.Error.AuthNoSession, "Dropbox"));
        return await RefreshAsync(stored, cancellationToken);
    }

    private async Task<string> RefreshAsync(StoredDropboxToken stored, CancellationToken cancellationToken)
    {
        // Concurrent requests that hit a 401 together must not each spend the refresh token.
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            // Another caller may have refreshed while this one waited. Skip the network call only if the
            // stored access token changed since `stored` was read: an expiry check would be wrong, because
            // ForceRefreshAsync runs after the server itself rejected the token, possibly before its expiry.
            var current = _tokenStore.Load();
            if (current is not null && !string.Equals(current.AccessToken, stored.AccessToken, StringComparison.Ordinal))
            {
                return current.AccessToken;
            }

            if (string.IsNullOrEmpty(stored.RefreshToken))
            {
                throw NotAuthenticated("There is no saved refresh token.", LocalizedText.Of(StringKeys.Error.AuthNoRefreshToken));
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _appKey,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = stored.RefreshToken,
                }),
            };

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var token = ParseTokenResponse(body, response.IsSuccessStatusCode);

            var accountLabel = stored.AccountLabel ?? await TryFetchAccountLabelAsync(token.AccessToken, cancellationToken);
            var refreshed = new StoredDropboxToken
            {
                AccessToken = token.AccessToken,
                // A refresh response does not carry a new refresh token *(unverified)*; keep the old one.
                RefreshToken = token.RefreshToken ?? stored.RefreshToken,
                ExpiresAt = _timeProvider.GetUtcNow().AddSeconds(token.ExpiresIn),
                AccountLabel = accountLabel,
            };
            _tokenStore.Save(refreshed);
            return refreshed.AccessToken;
        }
        catch (HttpRequestException ex)
        {
            throw NotAuthenticated($"Could not renew the Dropbox session: {ex.Message}", LocalizedText.Of(StringKeys.Error.AuthRefreshFailed, "Dropbox", ex.Message));
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<DropboxTokenResponse> ExchangeCodeForTokenAsync(string code, string verifier, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _appKey,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri,
                ["code_verifier"] = verifier,
            }),
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseTokenResponse(body, response.IsSuccessStatusCode);
    }

    private static DropboxTokenResponse ParseTokenResponse(string body, bool wasSuccessStatus)
    {
        DropboxTokenResponse? token;
        try
        {
            token = JsonSerializer.Deserialize(body, AppJsonContext.Default.DropboxTokenResponse);
        }
        catch (JsonException)
        {
            throw NotAuthenticated("The token endpoint returned an unreadable response.", LocalizedText.Of(StringKeys.Error.AuthTokenUnparsable));
        }

        if (token is null || !wasSuccessStatus || string.IsNullOrEmpty(token.AccessToken))
        {
            var reason = token?.ErrorDescription ?? token?.Error ?? "unknown error";
            throw NotAuthenticated($"Dropbox sign-in failed: {reason}", LocalizedText.Of(StringKeys.Error.AuthSignInFailed, "Dropbox", reason));
        }

        return token;
    }

    /// <summary>
    /// The account label is cosmetic (shown in the Settings card), so a failure to fetch it must not fail
    /// sign-in itself. `get_current_account` takes no argument, so it is sent with no body and no
    /// Content-Type, as Dropbox's own example does *(unverified: L1 records whether that is accepted)*.
    /// </summary>
    private async Task<string?> TryFetchAccountLabelAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, AccountEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var account = JsonSerializer.Deserialize(body, AppJsonContext.Default.DropboxAccount);
            return string.IsNullOrEmpty(account?.Email) ? null : account.Email;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task TryRevokeAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best effort: signing out must work offline, and an already-expired token cannot be revoked anyway.
        }
    }

    private string BuildAuthorizeUrl(string codeChallenge, string state)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["client_id"] = _appKey;
        query["response_type"] = "code";
        query["redirect_uri"] = RedirectUri;
        query["code_challenge"] = codeChallenge;
        query["code_challenge_method"] = "S256";
        query["token_access_type"] = "offline";
        query["scope"] = Scopes;
        query["state"] = state;
        return $"{AuthorizeEndpoint}?{query}";
    }

    private static void TryLaunchBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No default browser to launch: the URL is still on the console through the Activity event,
            // so sign-in can go on by hand.
        }
    }

    private static async Task<string> WaitForRedirectAsync(HttpListener listener, string expectedState, CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(listener.Stop);
        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        var query = HttpUtility.ParseQueryString(context.Request.Url?.Query ?? string.Empty);
        var error = query["error"];
        var code = query["code"];
        var state = query["state"];

        var responseHtml = error is null
            ? "<html><body>Signed in to Dropbox. You can close this tab.</body></html>"
            : $"<html><body>Dropbox sign-in failed: {WebUtility.HtmlEncode(query["error_description"] ?? error)}</body></html>";
        var buffer = Encoding.UTF8.GetBytes(responseHtml);
        context.Response.ContentType = "text/html";
        context.Response.ContentLength64 = buffer.Length;
        await context.Response.OutputStream.WriteAsync(buffer, cancellationToken);
        context.Response.Close();

        if (error is not null)
        {
            throw NotAuthenticated(
                $"Dropbox sign-in was cancelled or failed: {query["error_description"] ?? error}",
                LocalizedText.Of(StringKeys.Error.AuthSignInCancelled, "Dropbox", query["error_description"] ?? error));
        }

        if (string.IsNullOrEmpty(code) || !string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            throw NotAuthenticated("The sign-in redirect was missing its code or carried an unexpected state.", LocalizedText.Of(StringKeys.Error.AuthBadRedirect));
        }

        return code;
    }

    internal static string GeneratePkceVerifier()
        // 32 random bytes, base64url-encoded: well within PKCE's 43-128 character requirement.
        => Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    internal static string ComputePkceChallenge(string verifier)
        => Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// <paramref name="message"/> is what reaches the CLI console and the crash log, so it stays English and
    /// greppable; <paramref name="detail"/> is what the interface shows (docs/PLAN-TECH-DEBT.md B6.5).
    /// </summary>
    private static DriveException NotAuthenticated(string message, LocalizedText detail)
        => new("Dropbox sign-in", exitCode: 1, stdout: string.Empty, stderr: message, message, DriveErrorKind.NotAuthenticated)
        {
            Detail = detail,
        };

    private static DriveException SignInTimedOut(TimeSpan timeout)
    {
        var minutes = timeout.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture);
        var message = $"Dropbox sign-in timed out after {minutes} minutes — no browser completed the login.";
        return new("Dropbox sign-in", exitCode: 1, stdout: string.Empty, stderr: message, message, DriveErrorKind.Timeout)
        {
            Detail = LocalizedText.Of(StringKeys.Error.AuthSignInTimeout, "Dropbox", minutes, "www.dropbox.com"),
        };
    }

    private static DriveException PortInUse(int port, string reason)
    {
        var message = $"Could not listen on port {port} for the Dropbox sign-in: {reason}. Another program is using it.";
        return new("Dropbox sign-in", exitCode: 1, stdout: string.Empty, stderr: message, message)
        {
            Detail = LocalizedText.Of(StringKeys.Error.AuthPortInUse, "Dropbox", port.ToString(CultureInfo.InvariantCulture)),
        };
    }
}
