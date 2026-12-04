using MyPersonalDrive.Services;
using MyPersonalDrive.Views;
using Xunit;

namespace MyPersonalDrive.Tests.Services;

/// <summary>
/// The inspector's persisted width (docs/archive/PLAN-UX-ROUND-6.md, 04 §5) and the rule that closes the inspector
/// on a narrow window (decision D21). The first is a setting with a default, a clamp and a round trip
/// through settings.json; the second is a pure layout decision, so it is checked without a window.
/// </summary>
[Collection(AppDataCollection.Name)]
public class InspectorWidthTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.AppData").FullName;
    private readonly string? _originalAppData;

    public InspectorWidthTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        Directory.Delete(_tempAppData, recursive: true);
    }

    [Fact]
    public void ANewInstall_StartsAt300()
    {
        Assert.Equal(300, new AppSettings().InspectorWidth);
        Assert.Equal(300, new AppSettingsService().Load().InspectorWidth);
    }

    [Theory]
    [InlineData(100, 260)]
    [InlineData(259.9, 260)]
    [InlineData(260, 260)]
    [InlineData(375, 375)]
    [InlineData(480, 480)]
    [InlineData(2000, 480)]
    [InlineData(double.NaN, 300)]
    [InlineData(double.PositiveInfinity, 300)]
    public void AnOutOfRangeWidth_IsClampedToTheRange(double written, double expected)
        => Assert.Equal(expected, new AppSettings { InspectorWidth = written }.InspectorWidth);

    [Fact]
    public void TheWidth_SurvivesARestart()
    {
        var service = new AppSettingsService();
        service.Update(settings => settings.InspectorWidth = 412);

        Assert.Equal(412, new AppSettingsService().Load().InspectorWidth);
    }

    [Fact]
    public void AHandEditedFile_IsClampedOnLoad()
    {
        var service = new AppSettingsService();
        File.WriteAllText(Path.Combine(service.BaseFolder, "settings.json"), "{ \"InspectorWidth\": 9000 }");

        Assert.Equal(480, service.Load().InspectorWidth);
    }

    [Fact]
    public void SavingAnotherSetting_KeepsTheWidth()
    {
        var service = new AppSettingsService();
        service.Update(settings => settings.InspectorWidth = 333);

        service.Update(settings => settings.ShowHiddenLocalFiles = true);

        Assert.Equal(333, service.Load().InspectorWidth);
    }

    // The window is 1280 wide at the start and the sidebar takes 236, so the content area is 1044 there
    // and 724 at the 960 minimum.

    [Theory]
    [InlineData(1044, 300, false, 0.5, true)]
    [InlineData(1044, 300, true, 0.5, true)]
    [InlineData(724, 300, false, 0.5, true)]
    [InlineData(724, 300, true, 0.5, false)]
    [InlineData(0, 300, true, 0.5, true)]
    public void TheInspector_ClosesWhenASplitPaneWouldBeTooNarrow(double gridWidth, double inspector, bool splitOpen, double share, bool fits)
        => Assert.Equal(fits, ExplorerView.InspectorFits(gridWidth, inspector, splitOpen, share));

    [Fact]
    public void TheInspector_JudgesTheNarrowerPaneAtItsShare()
    {
        // 1044 wide, split open, cloud pane dragged to 90 %: the local pane would be about 40 px.
        Assert.False(ExplorerView.InspectorFits(1044, 300, splitOpen: true, cloudShare: 0.9));
        Assert.True(ExplorerView.InspectorFits(1044, 300, splitOpen: true, cloudShare: 0.6));
    }

    [Fact]
    public void TheDragLimit_NeverTripsTheAutoClose()
    {
        foreach (var split in new[] { false, true })
        {
            var max = ExplorerView.MaxInspectorWidth(900, split, 0.5);

            Assert.InRange(max, AppSettings.MinInspectorWidth, AppSettings.MaxInspectorWidth);
            Assert.True(ExplorerView.InspectorFits(900, max, split, 0.5) || max == AppSettings.MinInspectorWidth);
        }
    }

    [Fact]
    public void TheMinimumListingWidth_IsTheD21Number()
        => Assert.Equal(278, ExplorerView.MinimumListingWidth);
}
