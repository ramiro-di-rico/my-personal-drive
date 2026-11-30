using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using MyPersonalDrive.Views;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// What every window test here shares: a settings folder of its own (the tests redirect
/// <c>XDG_CONFIG_HOME</c>, and ExplorerView reads and writes <c>InspectorWidth</c> through
/// <see cref="AppSettingsService"/>, so the files are per test), a real <see cref="MainWindow"/> over a
/// real view model with a fake CLI behind it, and the helpers to lay it out, pump it and read it back.
///
/// A base class and not a copy per file, and not inheritance from <see cref="WindowLayoutTests"/>:
/// xUnit runs a test once for every class that inherits it, which is why
/// <see cref="KeyboardTests"/> runs the whole layout suite a second time. New suites derive from here
/// instead, so each test runs once.
/// </summary>
public abstract class UiTestBase : IDisposable
{
    protected const double WindowWidth = 1280;
    protected const double WindowHeight = 800;

    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.UiTests").FullName;
    private readonly string? _originalAppData;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-ui-{Guid.NewGuid():N}.db");

    /// <summary>Every window a test opened; all closed with it.</summary>
    private readonly List<Window> _windows = [];

    /// <summary>Windows a narrow-listing test opened besides the main one; closed with it.</summary>
    protected readonly List<Window> Hosts = [];

    protected UiTestBase()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
    }

    public void Dispose()
    {
        // Closed, or its fire-and-forget refreshes keep posting to the shared dispatcher and run
        // inside the *next* test's pump — which empties that test's listing and reads as a keyboard
        // that does not work. Every one of these tests passes alone; four of them failed together
        // until this line existed.
        foreach (var window in _windows)
        {
            window.Close();
        }

        foreach (var host in Hosts)
        {
            host.Close();
        }

        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _originalAppData);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempAppData, recursive: true);
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The fake CLI behind the window built by <see cref="Show"/>, for seeding a listing.</summary>
    protected FakeCliExecutor Executor { get; private set; } = new();

    /// <summary>The settings file the window reads, as a fresh <see cref="AppSettingsService"/> sees it.</summary>
    protected static AppSettings LoadSettings() => new AppSettingsService().Load();

    private MainWindowViewModel BuildViewModel(Action<AppSettings>? configure, string? rawSettingsJson, bool cleanStart)
    {
        var settings = new AppSettings
        {
            CliPath = "/usr/bin/proton-drive",
            IsAuthenticated = true,
        };
        configure?.Invoke(settings);
        var service = new AppSettingsService();
        service.Save(settings);

        // A hand-edited file, for the tests that have to read a value the AppSettings setters would
        // already have clamped on the way out.
        if (rawSettingsJson is not null)
        {
            File.WriteAllText(Path.Combine(service.BaseFolder, "settings.json"), rawSettingsJson);
        }

        Executor = new FakeCliExecutor();
        if (cleanStart)
        {
            // The window's own startup load (OnOpened -> InitializeAsync) asks the CLI for the root
            // folder. Left unanswered it throws, and the failure lands in the alert strip, which is a
            // row of the shell's layout: a test that measures the shell wants the quiet startup.
            Executor.RespondForPath("/my-files", "[]");
            for (var i = 0; i < 30; i++)
            {
                Executor.EnqueueOutput("[]");
            }
        }

        var provider = new ProtonDriveProvider(new ProtonDriveService(Executor));
        var syncStore = new SyncStateStore(_dbPath);
        var syncExecutor = new SyncExecutor(provider.Operations, syncStore, new LocalScanner(), new RemoteScanner(provider));

        return new MainWindowViewModel(
            provider,
            new DriveCacheService(Path.Combine(_tempAppData, "cache.db")),
            new AppSettingsService(),
            new SyncPanelViewModel(syncStore, syncExecutor, new SyncCrashRecovery(syncStore)));
    }

    /// <summary>
    /// A window carrying a real view model, shown and laid out. Deliberately not <c>Show()</c>n
    /// through the normal startup path: <c>OnOpened</c> would run <c>InitializeAsync</c> against
    /// the fake CLI and leave the listing at whatever that returned, and these tests want to place
    /// their own rows.
    ///
    /// <paramref name="configure"/> edits the settings file the view model and the explorer read at
    /// startup; <paramref name="width"/> and <paramref name="height"/> are the window's size, which a
    /// headless window cannot change once it is shown, so a test that needs another width opens
    /// another window.
    /// </summary>
    protected (MainWindow Window, MainWindowViewModel ViewModel) Show(
        Action<AppSettings>? configure = null,
        double width = WindowWidth,
        double height = WindowHeight,
        string? rawSettingsJson = null,
        bool cleanStart = false)
    {
        var viewModel = BuildViewModel(configure, rawSettingsJson, cleanStart);
        var window = new MainWindow
        {
            DataContext = viewModel,
            Width = width,
            Height = height,
        };

        window.Show();
        Layout(window, width, height);
        _windows.Add(window);
        return (window, viewModel);
    }

    /// <summary>
    /// <see cref="Show"/> with a quiet CLI, then the startup load run to the end: the window's own
    /// fire-and-forget refresh would otherwise empty a listing a test placed under its first pump
    /// (see KeyboardTests.ShowWithRows).
    /// </summary>
    protected (MainWindow Window, MainWindowViewModel ViewModel) ShowReady(
        Action<AppSettings>? configure = null,
        double width = WindowWidth,
        double height = WindowHeight,
        string? rawSettingsJson = null)
    {
        var (window, viewModel) = Show(configure, width, height, rawSettingsJson, cleanStart: true);
        for (var i = 0; i < 50 && viewModel.IsLoading; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }

        Pump(window, width, height);
        return (window, viewModel);
    }

    protected static void Layout(Window window) => Layout(window, WindowWidth);

    /// <summary>
    /// Lays the window out at an explicit width. Setting <c>Window.Width</c> alone is not enough
    /// here: these tests measure and arrange by hand, so the size they pass is the size that
    /// counts, and a narrow-window test that only set the property was still arranged at 1280.
    /// </summary>
    protected static void Layout(Window window, double width) => Layout(window, width, WindowHeight);

    protected static void Layout(Window window, double width, double height)
    {
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        window.UpdateLayout();
    }

    /// <summary>
    /// Runs everything that is pending, then lays the window out, until nothing moves. A listing decides
    /// its columns from its own width during layout and the explorer sizes the inspector from its grid's
    /// size, so one pass is never enough; and a post to the dispatcher (the focus request of D1 is one, at
    /// Background priority) only runs when the dispatcher is pumped, which a layout pass does not do.
    /// </summary>
    protected static void Pump(Window window, double width = WindowWidth, double height = WindowHeight)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Layout(window, width, height);
        }
    }

    protected static T Named<T>(Window window, string name) where T : Control
        => window.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    protected static DriveItem RemoteItem(string name, bool isFolder = false)
        => new($"/my-files/{name}", name, IsFolder: isFolder, Size: 1024,
            ModifiedAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    /// <summary>A folder of its own with <paramref name="count"/> subfolders, for the local pane to list.</summary>
    protected static string LocalFolder(int count)
    {
        var folder = Directory.CreateTempSubdirectory("MyPersonalDrive.UiTests.Local").FullName;
        for (var i = 0; i < count; i++)
        {
            Directory.CreateDirectory(Path.Combine(folder, $"folder-{i:00}"));
        }

        return folder;
    }

    /// <summary>The cells grid of a listing's first row: the one with the table's columns.</summary>
    protected static Grid FirstRowCells(ListBox listing)
        => listing.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("tableRow"))
            .GetVisualDescendants().OfType<Grid>().First(grid => grid.ColumnDefinitions.Count >= 5);

    protected static Grid HeaderCells(Views.Explorer.ListingHeader header)
        => header.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "Columns");

    protected static double[] ColumnWidths(Grid grid)
        => grid.ColumnDefinitions.Select(column => column.ActualWidth).ToArray();

    protected static Control CellIn(Grid grid, int column)
        => grid.Children.Single(child => Grid.GetColumn(child) == column);

    /// <summary>The control's rectangle in window coordinates.</summary>
    protected static Rect BoundsIn(Window window, Visual visual)
        => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);

    /// <summary>A real left click through the headless pointer: press, release, then the dispatcher runs.</summary>
    protected static void Click(Window window, Control target)
    {
        var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    protected static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, string.Empty);
        Dispatcher.UIThread.RunJobs();
    }

    protected static Visual? FocusedElement(Window window)
        => TopLevel.GetTopLevel(window)?.FocusManager?.GetFocusedElement() as Visual;

    /// <summary>The window's explorer page (it is in the tree whichever page is showing).</summary>
    protected static ExplorerView ExplorerOf(Window window)
        => window.GetVisualDescendants().OfType<ExplorerView>().Single();

    protected static Grid ColumnsGridOf(Window window) => Named<Grid>(window, "ExplorerColumnsGrid");

    /// <summary>
    /// Finds a nav button the way a screen reader would, by its accessible name or, for the ones that
    /// carry their label as content, by the text inside.
    /// </summary>
    protected static Button ButtonNamed(Visual root, string name)
        => root.GetVisualDescendants().OfType<Button>().First(button =>
            button.IsEffectivelyVisible
            && ((string?)button.GetValue(Avalonia.Automation.AutomationProperties.NameProperty) == name
                || button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == name)));
}
