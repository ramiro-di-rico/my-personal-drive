using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Dropbox;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The Settings page with Dropbox active (docs/PLAN-CLOUD-PROVIDERS.md P11.10): its account card, its note and the App key
/// field are on screen, the other providers' credential fields are not, and typing a key is saved. A view-model test cannot
/// see a binding to a property that does not exist, or a card that is never made visible.
/// </summary>
public class DropboxSettingsTests : UiTestBase
{
    /// <summary>Answers every request with a 401, so nothing here ever reaches the network.</summary>
    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }

    private async Task<(MainWindow Window, MyPersonalDrive.ViewModels.MainWindowViewModel ViewModel)> ShowSettingsWithDropboxActiveAsync(double width = WindowWidth, double height = WindowHeight)
    {
        var (window, viewModel) = ShowReady(width: width, height: height);
        var tokens = new DropboxTokenStore(Path.Combine(AppContext.BaseDirectory, $"dropbox-ui-{Guid.NewGuid():N}"));
        var authenticator = new DropboxAuthenticator(string.Empty, tokens, new HttpClient(new OfflineHandler()));
        var provider = new DropboxProvider(authenticator, new DropboxHttpClient(authenticator, new HttpClient(new OfflineHandler())));

        var cache = new DriveCacheService(Path.Combine(Path.GetTempPath(), $"dropbox-ui-cache-{Guid.NewGuid():N}.db"));
        await cache.SyncItemsAsync("/", [new DriveItem("/seed.txt", "seed.txt", IsFolder: false)]);
        viewModel.AddBrowsableAccount(provider, cache);

        await viewModel.SwitchToDropboxCommand.ExecuteAsync();
        await viewModel.ShowSettingsCommand.ExecuteAsync();
        Pump(window, width, height);
        return (window, viewModel);
    }

    private static IEnumerable<T> Visible<T>(Window window) where T : Control
        => window.GetVisualDescendants().OfType<SettingsView>().Single().GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task WithDropboxActive_TheAppKeyFieldAndItsNoteAreShown()
    {
        var (window, viewModel) = await ShowSettingsWithDropboxActiveAsync();

        Assert.True(viewModel.IsDropboxActive);
        var key = Assert.Single(Visible<TextBox>(window), box => box.PlaceholderText == "Dropbox app key");
        Assert.Equal("App key", Avalonia.Automation.AutomationProperties.GetName(key));
        Assert.Contains(Visible<TextBlock>(window), t => t.Text == "Connection to your Dropbox account");
        Assert.Contains(Visible<TextBlock>(window), t => t.Text is not null && t.Text.Contains("127.0.0.1:53682", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task WithDropboxActive_NoOtherProvidersCredentialFieldIsShown_AndThereIsNoSecretField()
    {
        var (window, _) = await ShowSettingsWithDropboxActiveAsync();

        Assert.DoesNotContain(Visible<TextBox>(window), box => box.PlaceholderText is { } p && (p.Contains("OAuth", StringComparison.Ordinal) || p.Contains("client", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(Visible<TextBox>(window), box => box.PasswordChar == '*');
    }

    [AvaloniaFact]
    public async Task TheDropboxAccountCard_OffersSignIn_WhileNoAccountIsConnected()
    {
        var (window, viewModel) = await ShowSettingsWithDropboxActiveAsync();

        Assert.False(viewModel.IsAuthenticated);
        Assert.Contains(Visible<TextBlock>(window), t => t.Text == "Dropbox"); // the card's own title
        Assert.Contains(Visible<TextBlock>(window), t => t.Text == "Sign in");
    }

    [AvaloniaFact]
    public async Task TypingAnAppKey_IsSavedToTheSettingsFile()
    {
        var (window, viewModel) = await ShowSettingsWithDropboxActiveAsync();
        var key = Visible<TextBox>(window).Single(box => box.PlaceholderText == "Dropbox app key");

        key.Text = "oqw6nykcm5kipz9";
        Pump(window);

        Assert.Equal("oqw6nykcm5kipz9", viewModel.DropboxAppKey);
        Assert.Equal("oqw6nykcm5kipz9", LoadSettings().DropboxAppKey);
    }

    [AvaloniaFact]
    public async Task EachAccountCard_ShowsItsOwnProviderNameNextToItsOwnAccountSummary()
    {
        var (window, viewModel) = await ShowSettingsWithDropboxActiveAsync();
        var names = new[] { "Proton Drive", "OneDrive", "Google Drive", "Dropbox", "Nextcloud", "Custom S3" };

        var labels = window.GetVisualDescendants().OfType<SettingsView>().Single().GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Classes.Contains("label") && t.Text is not null && names.Contains(t.Text))
            .Select(t => t.Text)
            .ToList();

        Assert.Equal(names, labels);
        Assert.Equal(names, viewModel.AvailableProviders.Select(p => p.DisplayName));
    }

    [AvaloniaTheory]
    [InlineData(1280, 800)]
    [InlineData(960, 600)]
    public async Task TheSettingsPageWithDropboxActive_KeepsItsAppKeyFieldInsideTheWindow(int width, int height)
    {
        var (window, _) = await ShowSettingsWithDropboxActiveAsync(width, height);
        var key = Visible<TextBox>(window).Single(box => box.PlaceholderText == "Dropbox app key");

        var bounds = BoundsIn(window, key);

        Assert.True(bounds.Width > 100, $"The App key field is only {bounds.Width:0} px wide.");
        Assert.True(bounds.Right <= width + 0.5, "The App key field runs past the window's right edge.");
    }
}
