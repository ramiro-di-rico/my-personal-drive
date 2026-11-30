using Microsoft.Data.Sqlite;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;
using MyPersonalDrive.Services.Providers;
using MyPersonalDrive.Services.Providers.Proton;
using MyPersonalDrive.Services.Sync;
using MyPersonalDrive.Tests.Fakes;
using MyPersonalDrive.ViewModels;
using MyPersonalDrive.ViewModels.Sync;
using Xunit;
using MyPersonalDrive.Tests;

namespace MyPersonalDrive.Tests.ViewModels;

/// <summary>
/// The in-app text viewer panel: opening it from a row or from the menu button, the loading state
/// while the (fake) download runs, and the failure and refusal paths. The real download-and-read
/// dance is <see cref="Services.TextFilePreviewServiceTests"/>'s job; this exercises only what the
/// view model does with whatever the loader hands back.
///
/// XDG_CONFIG_HOME is redirected for the reason described in <see cref="AppDataCollection"/>.
/// </summary>
[Collection(AppDataCollection.Name)]
public class MainWindowTextViewerTests : IDisposable
{
    private readonly string _tempAppData = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.TextViewer").FullName;
    private readonly string? _originalAppData;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mypersonaldrive-text-viewer-{Guid.NewGuid():N}.db");

    public MainWindowTextViewerTests()
    {
        _originalAppData = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _tempAppData);
    }

    public void Dispose()
    {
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

    private sealed class FakeLoader : ITextFilePreviewLoader
    {
        private readonly Func<DriveItem, Task<TextFilePreview>> _respond;

        public FakeLoader(Func<DriveItem, Task<TextFilePreview>> respond) => _respond = respond;

        public List<DriveItem> Requests { get; } = [];

        public Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
        {
            Requests.Add(item);
            return _respond(item);
        }
    }

    private sealed class FakeImageLoader : IImageFilePreviewLoader
    {
        private readonly Func<DriveItem, Task<ImageFilePreview>> _respond;

        public FakeImageLoader(Func<DriveItem, Task<ImageFilePreview>> respond) => _respond = respond;

        public List<DriveItem> Requests { get; } = [];

        public Task<ImageFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
        {
            Requests.Add(item);
            return _respond(item);
        }
    }

    private MainWindowViewModel Build(ITextFilePreviewLoader? loader, IImageFilePreviewLoader? imageLoader = null)
    {
        var service = new ProtonDriveService(new FakeCliExecutor());
        var provider = new ProtonDriveProvider(service);
        var store = new SyncStateStore(_dbPath);
        var syncExecutor = new SyncExecutor(provider.Operations, store, new LocalScanner(), new RemoteScanner(provider));
        var panel = new SyncPanelViewModel(store, syncExecutor, new SyncCrashRecovery(store));
        return new MainWindowViewModel(
            provider,
            new DriveCacheService(Path.Combine(_tempAppData, "cache.db")),
            new AppSettingsService(),
            panel,
            previewLoader: loader,
            imagePreviewLoader: imageLoader);
    }

    private static DriveItem TextItem(string name = "notes.txt") => new($"/my-files/{name}", name, IsFolder: false, Size: 32);

    private static DriveItem ImageItem(string name = "photo.jpg") => new($"/my-files/{name}", name, IsFolder: false, Size: 32);

    [Fact]
    public async Task PreviewItemAsync_OpensThePanelWithTheLoadedText()
    {
        var loader = new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, "hola\nmundo\n", 2, 11, IsTruncated: false, IsBinary: false, "UTF-8")));
        var sut = Build(loader);

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.True(sut.Preview.IsViewerVisible);
        Assert.False(sut.Preview.IsViewerLoading);
        Assert.Equal("notes.txt", sut.Preview.ViewerTitle);
        Assert.Equal("/my-files/notes.txt", sut.Preview.ViewerPath);
        Assert.Equal("hola\nmundo\n", sut.Preview.ViewerText);
        Assert.Contains("2", sut.Preview.ViewerNote);
        Assert.False(sut.IsWarning);
    }

    [Fact]
    public async Task PreviewItemAsync_OnABinaryFile_ShowsNoTextAndWarns()
    {
        var loader = new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, string.Empty, 0, 4096, IsTruncated: false, IsBinary: true, "binary")));
        var sut = Build(loader);

        await sut.Preview.PreviewItemAsync(TextItem("mystery"));

        Assert.True(sut.Preview.IsViewerVisible);
        Assert.Equal(string.Empty, sut.Preview.ViewerText);
        Assert.False(sut.Preview.HasViewerText);
        Assert.True(sut.IsWarning);
    }

    [Fact]
    public async Task PreviewItemAsync_WhenTheLoaderThrows_SurfacesTheErrorInsteadOfThrowing()
    {
        var loader = new FakeLoader(_ => throw new InvalidOperationException("boom"));
        var sut = Build(loader);

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.True(sut.IsWarning);
        Assert.Contains("boom", sut.StatusMessage);
    }

    [Fact]
    public async Task PreviewItemAsync_RefusesAFileThePolicyExcludes()
    {
        var loader = new FakeLoader(_ => throw new InvalidOperationException("should not be called"));
        var sut = Build(loader);

        await sut.Preview.PreviewItemAsync(new DriveItem("/my-files/movie.mp4", "movie.mp4", IsFolder: false, Size: 32));

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.Empty(loader.Requests);
        Assert.True(sut.IsWarning);
    }

    [Fact]
    public async Task PreviewItemAsync_WithNoLoaderConfigured_DegradesInsteadOfThrowing()
    {
        var sut = Build(loader: null);

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.True(sut.IsWarning);
    }

    [Fact]
    public async Task CloseViewerCommand_HidesThePanelAndClearsTheText()
    {
        var loader = new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, "content", 1, 7, IsTruncated: false, IsBinary: false, "UTF-8")));
        var sut = Build(loader);
        await sut.Preview.PreviewItemAsync(TextItem());

        await sut.Preview.CloseViewerCommand.ExecuteAsync();

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.Equal(string.Empty, sut.Preview.ViewerText);
    }

    [Fact]
    public void ViewSelectedFileCommand_WithNoSelection_CannotExecute()
    {
        var loader = new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, "x", 1, 1, IsTruncated: false, IsBinary: false, "UTF-8")));
        var sut = Build(loader);

        Assert.False(sut.ViewSelectedFileCommand.CanExecute(null));
    }

    [Fact]
    public async Task PreviewItemAsync_OnAnImage_RoutesToTheImageLoaderAndFillsTheImagePanel()
    {
        byte[] bytes = [1, 2, 3, 4];
        var textLoader = new FakeLoader(_ => throw new InvalidOperationException("should not be called for an image"));
        var imageLoader = new FakeImageLoader(item => Task.FromResult(new ImageFilePreview(item.Path, item.Name, bytes, bytes.Length)));
        var sut = Build(textLoader, imageLoader);

        await sut.Preview.PreviewItemAsync(ImageItem());

        Assert.True(sut.Preview.IsViewerVisible);
        Assert.False(sut.Preview.IsViewerLoading);
        Assert.Equal(bytes, sut.Preview.ViewerImageBytes);
        Assert.True(sut.Preview.HasViewerImage);
        Assert.False(sut.Preview.HasViewerText);
        Assert.Empty(textLoader.Requests);
        Assert.False(sut.IsWarning);
    }

    [Fact]
    public async Task PreviewItemAsync_SwitchingFromImageToText_ClearsThePreviousImage()
    {
        byte[] bytes = [9, 9, 9];
        var textLoader = new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, "hola", 1, 4, IsTruncated: false, IsBinary: false, "UTF-8")));
        var imageLoader = new FakeImageLoader(item => Task.FromResult(new ImageFilePreview(item.Path, item.Name, bytes, bytes.Length)));
        var sut = Build(textLoader, imageLoader);

        await sut.Preview.PreviewItemAsync(ImageItem());
        Assert.True(sut.Preview.HasViewerImage);

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.False(sut.Preview.HasViewerImage);
        Assert.Null(sut.Preview.ViewerImageBytes);
        Assert.True(sut.Preview.HasViewerText);
    }

    [Fact]
    public async Task PreviewItemAsync_WithNoImageLoaderConfigured_DegradesInsteadOfThrowing()
    {
        var textLoader = new FakeLoader(_ => throw new InvalidOperationException("should not be called"));
        var sut = Build(textLoader, imageLoader: null);

        await sut.Preview.PreviewItemAsync(ImageItem());

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.True(sut.IsWarning);
    }

    [Fact]
    public async Task PreviewItemAsync_RefusesAnImageThePolicyExcludes()
    {
        var textLoader = new FakeLoader(_ => throw new InvalidOperationException("should not be called"));
        var imageLoader = new FakeImageLoader(_ => throw new InvalidOperationException("should not be called"));
        var sut = Build(textLoader, imageLoader);

        // A RAW camera format: classified as FileKind.Image, but not something the bitmap viewer
        // can decode (ImagePreviewPolicyTests covers the policy itself).
        await sut.Preview.PreviewItemAsync(new DriveItem("/my-files/shot.cr2", "shot.cr2", IsFolder: false, Size: 32));

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.Empty(imageLoader.Requests);
        Assert.True(sut.IsWarning);
    }

    [Fact]
    public async Task CloseViewerCommand_AlsoClearsAPreviewedImage()
    {
        byte[] bytes = [1, 2, 3];
        var imageLoader = new FakeImageLoader(item => Task.FromResult(new ImageFilePreview(item.Path, item.Name, bytes, bytes.Length)));
        var sut = Build(loader: null, imageLoader);
        await sut.Preview.PreviewItemAsync(ImageItem());

        await sut.Preview.CloseViewerCommand.ExecuteAsync();

        Assert.False(sut.Preview.IsViewerVisible);
        Assert.Null(sut.Preview.ViewerImageBytes);
        Assert.False(sut.Preview.HasViewerImage);
    }

    // ------------------------------------------------------------------ editing

    /// <summary>A loader that can also save, the way TextFilePreviewService does.</summary>
    private sealed class FakeEditableLoader : ITextFilePreviewLoader, ITextFileSaver
    {
        private readonly string _text;
        private readonly bool _truncated;

        public FakeEditableLoader(string text = "hola\nmundo\n", bool truncated = false)
        {
            _text = text;
            _truncated = truncated;
        }

        public Queue<Func<TextFileSaveResult>> SaveResponses { get; } = new();
        public List<(DriveItem Opened, string Text, string Encoding, bool Overwrite)> Saves { get; } = [];

        public Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
            => Task.FromResult(new TextFilePreview(item.Path, item.Name, _text, 2, _text.Length, _truncated, IsBinary: false, "UTF-8"));

        public Task<TextFileSaveResult> SaveAsync(DriveItem opened, string text, string encodingName, bool overwriteRemoteChanges, CancellationToken cancellationToken = default)
        {
            Saves.Add((opened, text, encodingName, overwriteRemoteChanges));
            return Task.FromResult(SaveResponses.Count > 0
                ? SaveResponses.Dequeue()()
                : new TextFileSaveResult(TextFileSaveOutcome.Saved, opened with { ContentHash = $"saved-{Saves.Count}" }, text.Length));
        }

        public List<(string Parent, string Name)> Creates { get; } = [];

        public Func<string, string, DriveItem>? CreateResponse { get; set; }

        public Task<DriveItem> CreateAsync(string parentPath, string name, CancellationToken cancellationToken = default)
        {
            Creates.Add((parentPath, name));
            return Task.FromResult(CreateResponse?.Invoke(parentPath, name)
                ?? new DriveItem($"{parentPath.TrimEnd('/')}/{name}", name, IsFolder: false, Size: 0, ContentHash: "empty"));
        }
    }

    private (MainWindowViewModel Sut, List<string> Questions) BuildEditable(FakeEditableLoader loader, params bool[] answers)
    {
        var sut = Build(loader);
        var questions = new List<string>();
        var queue = new Queue<bool>(answers);
        sut.RequestConfirmationAsync = question =>
        {
            questions.Add(question);
            return Task.FromResult(queue.Count > 0 && queue.Dequeue());
        };
        return (sut, questions);
    }

    [Fact]
    public async Task AFullyLoadedTextFile_CanBeEdited_AndSaved()
    {
        var loader = new FakeEditableLoader();
        var (sut, questions) = BuildEditable(loader);
        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.True(sut.Preview.CanEditViewerText);
        await sut.Preview.EditCommand.ExecuteAsync();
        Assert.True(sut.Preview.IsEditing);
        Assert.Equal("hola\nmundo\n", sut.Preview.EditorText);
        Assert.False(sut.Preview.HasUnsavedChanges);
        Assert.False(sut.Preview.SaveCommand.CanExecute(null)); // nothing to save yet

        sut.Preview.EditorText = "hola\nmundo editado\n";
        Assert.True(sut.Preview.HasUnsavedChanges);
        await sut.Preview.SaveCommand.ExecuteAsync();

        var save = Assert.Single(loader.Saves);
        Assert.Equal("/my-files/notes.txt", save.Opened.Path);
        Assert.Equal("hola\nmundo editado\n", save.Text);
        Assert.Equal("UTF-8", save.Encoding);
        Assert.False(save.Overwrite);
        Assert.Empty(questions);
        Assert.True(sut.Preview.IsEditing); // still open, on the saved text
        Assert.False(sut.Preview.HasUnsavedChanges);
        Assert.Equal("hola\nmundo editado\n", sut.Preview.ViewerText);
        Assert.False(sut.IsWarning);
    }

    [Fact]
    public async Task ASecondSave_ComparesAgainstTheFirstSave_NotTheOriginal()
    {
        var loader = new FakeEditableLoader();
        var (sut, _) = BuildEditable(loader);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();

        sut.Preview.EditorText = "one";
        await sut.Preview.SaveCommand.ExecuteAsync();
        sut.Preview.EditorText = "two";
        await sut.Preview.SaveCommand.ExecuteAsync();

        Assert.Equal("saved-1", loader.Saves[1].Opened.ContentHash);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATruncatedFile_OrALoaderThatCannotSave_IsReadOnly(bool truncated)
    {
        var sut = truncated
            ? Build(new FakeEditableLoader(truncated: true))
            : Build(new FakeLoader(item => Task.FromResult(
                new TextFilePreview(item.Path, item.Name, "hola", 1, 4, IsTruncated: false, IsBinary: false, "UTF-8"))));

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.False(sut.Preview.CanEditViewerText);
        Assert.False(sut.Preview.EditCommand.CanExecute(null));
    }

    [Fact]
    public async Task ARemoteChange_IsOnlyOverwrittenWhenTheUserSaysSo()
    {
        var loader = new FakeEditableLoader();
        loader.SaveResponses.Enqueue(() => new TextFileSaveResult(TextFileSaveOutcome.ChangedRemotely, TextItem() with { ContentHash = "theirs" }, 0));
        var (sut, questions) = BuildEditable(loader, false);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();
        sut.Preview.EditorText = "mine";

        await sut.Preview.SaveCommand.ExecuteAsync();

        Assert.Single(questions);
        Assert.Contains("notes.txt", questions[0]);
        Assert.Single(loader.Saves); // declined: no forced save
        Assert.True(sut.Preview.HasUnsavedChanges);

        loader.SaveResponses.Enqueue(() => new TextFileSaveResult(TextFileSaveOutcome.ChangedRemotely, TextItem() with { ContentHash = "theirs" }, 0));
        sut.RequestConfirmationAsync = _ => Task.FromResult(true);
        await sut.Preview.SaveCommand.ExecuteAsync();

        Assert.Equal(3, loader.Saves.Count);
        Assert.True(loader.Saves[2].Overwrite);
        Assert.False(sut.Preview.HasUnsavedChanges);
    }

    [Fact]
    public async Task ASaveFailure_IsReported_AndTheEditsAreKept()
    {
        var loader = new FakeEditableLoader();
        loader.SaveResponses.Enqueue(() => throw new DriveException("upload", 1, "", "network down", "network down", DriveErrorKind.Network));
        var (sut, _) = BuildEditable(loader);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();
        sut.Preview.EditorText = "mine";

        await sut.Preview.SaveCommand.ExecuteAsync();

        Assert.True(sut.IsWarning);
        Assert.True(sut.Preview.IsEditing);
        Assert.Equal("mine", sut.Preview.EditorText);
        Assert.True(sut.Preview.HasUnsavedChanges);
        Assert.False(sut.Preview.IsSaving);
    }

    [Fact]
    public async Task ClosingWithUnsavedChanges_AsksFirst_AndKeepsTheEditorWhenDeclined()
    {
        var (sut, questions) = BuildEditable(new FakeEditableLoader(), false, true);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();
        sut.Preview.EditorText = "mine";

        await sut.Preview.CloseViewerCommand.ExecuteAsync();
        Assert.Single(questions);
        Assert.True(sut.Preview.IsViewerVisible);
        Assert.Equal("mine", sut.Preview.EditorText);

        await sut.Preview.CloseViewerCommand.ExecuteAsync();
        Assert.Equal(2, questions.Count);
        Assert.False(sut.Preview.IsViewerVisible);
        Assert.False(sut.Preview.IsEditing);
    }

    [Fact]
    public async Task OpeningAnotherFileWithUnsavedChanges_AsksFirst()
    {
        var loader = new FakeEditableLoader();
        var (sut, questions) = BuildEditable(loader, false);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();
        sut.Preview.EditorText = "mine";

        await sut.Preview.PreviewItemAsync(TextItem("other.txt"));

        Assert.Single(questions);
        Assert.Equal("notes.txt", sut.Preview.ViewerTitle);
        Assert.Equal("mine", sut.Preview.EditorText);
    }

    [Fact]
    public async Task LeavingTheEditor_WithoutChanges_AsksNothing()
    {
        var (sut, questions) = BuildEditable(new FakeEditableLoader());
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();

        await sut.Preview.StopEditingCommand.ExecuteAsync();

        Assert.Empty(questions);
        Assert.False(sut.Preview.IsEditing);
        Assert.True(sut.Preview.ShowsReadOnlyText);
        Assert.True(sut.Preview.CanEditViewerText);
    }

    [Theory]
    [InlineData("a\r\nb\r\n", "\r\n")]
    [InlineData("a\nb\n", "\n")]
    public async Task EnterInsertsTheFilesOwnLineEnding(string text, string expected)
    {
        var sut = Build(new FakeEditableLoader(text));

        await sut.Preview.PreviewItemAsync(TextItem());

        Assert.Equal(expected, sut.Preview.EditorNewLine);
    }

    // ------------------------------------------------------------------ new text file

    private (MainWindowViewModel Sut, FakeEditableLoader Loader) BuildSignedIn(ITextFilePreviewLoader? loader = null)
    {
        new AppSettingsService().Save(new AppSettings { CliPath = "/usr/bin/proton-drive", IsAuthenticated = true });
        var editable = loader as FakeEditableLoader ?? new FakeEditableLoader();
        return (Build(loader ?? editable), editable);
    }

    [Fact]
    public async Task NewTextFile_IsCreatedInTheOpenFolder_AndOpensInTheEditor()
    {
        var (sut, loader) = BuildSignedIn();
        sut.RequestCreateTextFileAsync = () => Task.FromResult<string?>(" ideas.md ");
        await sut.ShowSyncCommand.ExecuteAsync(); // New is reachable from another page too

        Assert.True(sut.CreateTextFileCommand.CanExecute(null));
        await sut.CreateTextFileCommand.ExecuteAsync();

        Assert.Equal([(sut.CurrentPath, "ideas.md")], loader.Creates);
        Assert.Equal(MainView.Explorer, sut.ActiveView);
        Assert.True(sut.Preview.IsViewerVisible);
        Assert.True(sut.Preview.IsEditing);
        Assert.Equal("ideas.md", sut.Preview.ViewerTitle);
        Assert.Equal(string.Empty, sut.Preview.EditorText);

        sut.Preview.EditorText = "first line\n";
        await sut.Preview.SaveCommand.ExecuteAsync();
        Assert.Equal("ideas.md", Assert.Single(loader.Saves).Opened.Name);
        Assert.Equal("UTF-8", loader.Saves[0].Encoding);
    }

    [Fact]
    public async Task NewTextFile_RefusesANameTheViewerCouldNotOpenAgain()
    {
        var (sut, loader) = BuildSignedIn();
        sut.RequestCreateTextFileAsync = () => Task.FromResult<string?>("report.docx");

        await sut.CreateTextFileCommand.ExecuteAsync();

        Assert.Empty(loader.Creates);
        Assert.True(sut.IsWarning);
        Assert.Contains("report.docx", sut.StatusMessage);
        Assert.False(sut.Preview.IsViewerVisible);
    }

    [Fact]
    public async Task NewTextFile_WhenTheNameIsTaken_ReportsIt_AndOpensNothing()
    {
        var (sut, loader) = BuildSignedIn();
        loader.CreateResponse = (_, name) => throw new LocalizedInvalidOperationException(
            $"There is already an item named '{name}'.", LocalizedText.Of(StringKeys.Error.TextCreateExists, name));
        sut.RequestCreateTextFileAsync = () => Task.FromResult<string?>("notes.txt");

        await sut.CreateTextFileCommand.ExecuteAsync();

        Assert.True(sut.IsWarning);
        Assert.Contains("notes.txt", sut.StatusMessage);
        Assert.False(sut.Preview.IsViewerVisible);
    }

    [Fact]
    public void NewTextFile_IsUnavailable_WhenTheLoaderCannotWrite()
    {
        var (sut, _) = BuildSignedIn(new FakeLoader(item => Task.FromResult(
            new TextFilePreview(item.Path, item.Name, "x", 1, 1, false, false, "UTF-8"))));

        Assert.False(sut.CreateTextFileCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------ leaving the viewer

    [Fact]
    public async Task GoingToAnotherPage_ClosesTheViewer_AndComingBackShowsTheListing()
    {
        var sut = Build(new FakeEditableLoader());
        await sut.Preview.PreviewItemAsync(TextItem());

        await sut.ShowSyncCommand.ExecuteAsync();
        Assert.False(sut.Preview.IsViewerVisible);
        Assert.Equal(MainView.Sync, sut.ActiveView);

        await sut.ShowExplorerCommand.ExecuteAsync();
        Assert.False(sut.Preview.IsViewerVisible);

        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.ShowExplorerCommand.ExecuteAsync(); // Explorer clicked while a file is open: the listing
        Assert.False(sut.Preview.IsViewerVisible);
    }

    [Fact]
    public async Task UnsavedEdits_KeptByTheUser_KeepThemWhereTheyAre()
    {
        var (sut, questions) = BuildEditable(new FakeEditableLoader(), false);
        await sut.Preview.PreviewItemAsync(TextItem());
        await sut.Preview.EditCommand.ExecuteAsync();
        sut.Preview.EditorText = "mine";

        await sut.ShowSettingsCommand.ExecuteAsync();

        Assert.Single(questions);
        Assert.Equal(MainView.Explorer, sut.ActiveView);
        Assert.True(sut.Preview.IsEditing);
        Assert.Equal("mine", sut.Preview.EditorText);
    }
}
