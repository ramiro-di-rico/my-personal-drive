using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using Xunit;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// docs/archive/PLAN-UX-ROUND-6.md C2, decision D15: the status bar's exit code, duration and result glyph come
/// from real properties on the console, set where the "[done] exit N" line is appended, never read back
/// out of the log text.
/// </summary>
[Collection(AppDataCollection.Name)]
public class ActivityConsoleStatusTests : IDisposable
{
    private const string Account = "proton";
    private const string Command = "filesystem size --json /my-files";

    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.ConsoleStatus").FullName;
    private readonly string? _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-03-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

    public ActivityConsoleStatusTests()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
        Localizer.Instance.SetLanguage(LanguageCatalog.DefaultCode);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Posts run inline: without a running Avalonia dispatcher a posted action would never execute.</summary>
    private ActivityConsoleViewModel Build()
        => new(new AppSettingsService(), new StatusSurface(LocalizedText.Of(StringKeys.Status.PickCliInitial), () => { }), _ => { }, _clock, action => action());

    private static ProviderActivity Started(string label = Command)
        => new(ActivityKind.Started, label, null, IsError: false, ExitCode: null, Duration: null);

    private static ProviderActivity Finished(int exitCode, bool isError, string label = Command)
        => new(ActivityKind.Finished, label, null, isError, exitCode, Duration: null);

    [Fact]
    public void BeforeAnyCommand_NothingIsReported()
    {
        var sut = Build();

        Assert.Null(sut.LastExitCode);
        Assert.Null(sut.LastDuration);
        Assert.Null(sut.LastSucceeded);
        Assert.Null(sut.LastCommand);
        Assert.Equal(string.Empty, sut.LastResultText);
        Assert.False(sut.IsCommandRunning);
    }

    [Fact]
    public void SuccessfulCommand_RecordsExitCodeDurationAndSuccess()
    {
        var sut = Build();

        sut.OnActivity(Account, Started());
        _clock.Advance(TimeSpan.FromMilliseconds(1100));
        sut.OnActivity(Account, Finished(0, isError: false));

        Assert.Equal(0, sut.LastExitCode);
        Assert.Equal(TimeSpan.FromMilliseconds(1100), sut.LastDuration);
        Assert.True(sut.LastSucceeded);
        Assert.Equal($"[{Account}] {Command}", sut.LastCommand);
        Assert.Equal("exit 0 · 1.1 s", sut.LastResultText);
        Assert.False(sut.IsCommandRunning);
    }

    [Fact]
    public void FailedCommand_RecordsItsOwnExitCodeAndFailure()
    {
        var sut = Build();

        sut.OnActivity(Account, Started());
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        sut.OnActivity(Account, Finished(2, isError: true));

        Assert.Equal(2, sut.LastExitCode);
        Assert.Equal(TimeSpan.FromMilliseconds(250), sut.LastDuration);
        Assert.False(sut.LastSucceeded);
        Assert.Equal("exit 2 · 250 ms", sut.LastResultText);
    }

    [Theory]
    [InlineData(0.4, "400 ms")]
    [InlineData(1.1, "1.1 s")]
    [InlineData(59.0, "59.0 s")]
    [InlineData(95.0, "1 min 35 s")]
    public void Duration_IsFormattedByMagnitude(double seconds, string expected)
    {
        var sut = Build();

        sut.OnActivity(Account, Started());
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        sut.OnActivity(Account, Finished(0, isError: false));

        Assert.Equal($"exit 0 · {expected}", sut.LastResultText);
    }

    [Fact]
    public void ADurationIsMeasuredFromTheMatchingStart_NotFromAnotherCommand()
    {
        var sut = Build();

        sut.OnActivity(Account, Started("first"));
        _clock.Advance(TimeSpan.FromSeconds(3));
        sut.OnActivity(Account, Started("second"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        sut.OnActivity(Account, Finished(0, isError: false, label: "second"));

        Assert.Equal(TimeSpan.FromSeconds(1), sut.LastDuration);
        Assert.Equal($"[{Account}] second", sut.LastCommand);

        _clock.Advance(TimeSpan.FromSeconds(2));
        sut.OnActivity(Account, Finished(0, isError: false, label: "first"));

        Assert.Equal(TimeSpan.FromSeconds(6), sut.LastDuration);
    }

    [Fact]
    public void FinishedWithNoStartSeen_KeepsTheExitCodeAndLeavesTheDurationUnknown()
    {
        var sut = Build();

        sut.OnActivity(Account, Finished(0, isError: false));

        Assert.Equal(0, sut.LastExitCode);
        Assert.Null(sut.LastDuration);
        Assert.True(sut.LastSucceeded);
        Assert.Equal("exit 0", sut.LastResultText);
    }

    [Fact]
    public void ACommandWithNoExitCode_HasNoResultText()
    {
        var sut = Build();

        sut.OnActivity(Account, Started());
        sut.OnActivity(Account, new ProviderActivity(ActivityKind.Finished, Command, null, IsError: false, ExitCode: null, Duration: null));

        Assert.Null(sut.LastExitCode);
        Assert.True(sut.LastSucceeded);
        Assert.Equal(string.Empty, sut.LastResultText);
    }

    [Fact]
    public void WhileACommandRuns_ThePreviousResultIsClearedAndTheConsoleReportsRunning()
    {
        var sut = Build();
        sut.OnActivity(Account, Started("one"));
        sut.OnActivity(Account, Finished(0, isError: false, label: "one"));
        Assert.True(sut.LastSucceeded);

        sut.OnActivity(Account, Started("two"));

        Assert.True(sut.IsCommandRunning);
        Assert.Equal($"[{Account}] two", sut.ActiveCommand);
        Assert.Null(sut.LastExitCode);
        Assert.Null(sut.LastDuration);
        Assert.Null(sut.LastSucceeded);
        Assert.Null(sut.LastCommand);

        _clock.Advance(TimeSpan.FromSeconds(2));
        sut.OnActivity(Account, Finished(1, isError: true, label: "two"));

        Assert.False(sut.IsCommandRunning);
        Assert.Equal(1, sut.LastExitCode);
        Assert.False(sut.LastSucceeded);
    }

    [Fact]
    public void IsCommandRunning_RaisesItsChangeNotification()
    {
        var sut = Build();
        var raised = new List<string?>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        sut.OnActivity(Account, Started());
        Assert.Contains(nameof(ActivityConsoleViewModel.IsCommandRunning), raised);

        raised.Clear();
        sut.OnActivity(Account, Finished(0, isError: false));
        Assert.Contains(nameof(ActivityConsoleViewModel.IsCommandRunning), raised);
        Assert.Contains(nameof(ActivityConsoleViewModel.LastResultText), raised);
        Assert.Contains(nameof(ActivityConsoleViewModel.LastSucceeded), raised);
    }

    [Fact]
    public async Task ClearingTheLog_ClearsTheLastResultToo()
    {
        var sut = Build();
        sut.OnActivity(Account, Started());
        sut.OnActivity(Account, Finished(0, isError: false));
        sut.AppendCommandLogLinesForTests(["[proton] [done] exit 0"]);

        await sut.ClearActivityCommand.ExecuteAsync();

        Assert.Null(sut.LastExitCode);
        Assert.Null(sut.LastDuration);
        Assert.Null(sut.LastSucceeded);
        Assert.Null(sut.LastCommand);
    }

    [Fact]
    public void TheResultText_FollowsTheLanguage_WithoutReparsingTheLog()
    {
        var sut = Build();
        sut.OnActivity(Account, Started());
        _clock.Advance(TimeSpan.FromMilliseconds(1100));
        sut.OnActivity(Account, Finished(0, isError: false));
        Assert.Equal("exit 0 · 1.1 s", sut.LastResultText);

        try
        {
            Localizer.Instance.SetLanguage("es");
            var expected = Localizer.Instance.F(StringKeys.StatusBar.ExitDuration, 0, "1,1 s");
            Assert.Equal(expected, sut.LastResultText);
        }
        finally
        {
            Localizer.Instance.SetLanguage(LanguageCatalog.DefaultCode);
        }
    }

    // --- Drawer tabs (docs/archive/PLAN-UX-ROUND-6.md C6, decision D14) ---

    [Fact]
    public void ANewInstall_StartsWithTheDrawerClosedOnTheLogTab()
    {
        Assert.False(new AppSettings().ShowCommandConsole);

        var sut = Build();

        Assert.False(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Log, sut.ActiveDrawerTab);
    }

    [Fact]
    public void AnExistingSettingsFile_KeepsItsConsoleValue()
    {
        // The property is serialized, so a file written before the default changed still says what the user had.
        var settings = new AppSettingsService();
        settings.Save(new AppSettings { ShowCommandConsole = true });
        Assert.True(Build().IsCommandConsoleVisible);

        settings.Save(new AppSettings { ShowCommandConsole = false });
        Assert.False(Build().IsCommandConsoleVisible);
    }

    [Fact]
    public async Task ShowTransfers_OpensTheClosedDrawerOnTheTransfersTab()
    {
        var sut = Build();

        await sut.ShowTransfersCommand.ExecuteAsync();

        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, sut.ActiveDrawerTab);
        Assert.True(new AppSettingsService().Load().ShowCommandConsole);
    }

    [Fact]
    public async Task ShowLog_OpensTheClosedDrawerOnTheLogTab()
    {
        var sut = Build();
        await sut.ShowTransfersCommand.ExecuteAsync();
        await sut.ToggleCommandConsoleCommand.ExecuteAsync();
        Assert.False(sut.IsCommandConsoleVisible);

        await sut.ShowLogCommand.ExecuteAsync();

        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Log, sut.ActiveDrawerTab);
    }

    [Fact]
    public async Task SwitchingTabs_WhileOpen_KeepsTheDrawerOpen()
    {
        var sut = Build();
        await sut.ShowLogCommand.ExecuteAsync();

        await sut.ShowTransfersCommand.ExecuteAsync();
        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, sut.ActiveDrawerTab);

        await sut.ShowLogCommand.ExecuteAsync();
        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Log, sut.ActiveDrawerTab);
    }

    [Fact]
    public async Task TheToggle_ReopensTheLastTabUsed()
    {
        var sut = Build();

        // The Ctrl+` binding is ToggleCommandConsoleCommand: a first press on a fresh start opens the log...
        await sut.ToggleCommandConsoleCommand.ExecuteAsync();
        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Log, sut.ActiveDrawerTab);

        // ...and after the Transfers tab was used, close and reopen lands on Transfers again.
        await sut.ShowTransfersCommand.ExecuteAsync();
        await sut.ToggleCommandConsoleCommand.ExecuteAsync();
        Assert.False(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, sut.ActiveDrawerTab);

        await sut.ToggleCommandConsoleCommand.ExecuteAsync();
        Assert.True(sut.IsCommandConsoleVisible);
        Assert.Equal(DrawerTab.Transfers, sut.ActiveDrawerTab);
    }

    [Fact]
    public async Task ChangingTheTab_RaisesPropertyChanged()
    {
        var sut = Build();
        var raised = new List<string?>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await sut.ShowTransfersCommand.ExecuteAsync();

        Assert.Contains(nameof(ActivityConsoleViewModel.ActiveDrawerTab), raised);
    }
}
