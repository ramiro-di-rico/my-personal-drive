using MyPersonalDrive.Models;
using MyPersonalDrive.Services;
using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.ViewModels;

/// <summary>
/// The in-app file viewer: text, images and PDFs, with the zoom that applies to the last two.
///
/// Z5 step 3 (docs/archive/PLAN-UX-ROUND-4.md#z5). The third cluster out of the view model. It owns the
/// three preview loaders, the cancellation source for an in-flight preview — which was already
/// disposed correctly here while two others in the parent were not (Z2) — and the panel's own
/// state. What it needs from outside is somewhere to report and a way to download, both handed in.
///
/// The loaders are settable rather than injected once: switching browser account swaps all three.
/// </summary>
public sealed class FilePreviewViewModel : ObservableObject
{
    private readonly AppSettingsService _settings;
    private readonly StatusSurface _status;

    /// <summary>
    /// How a provider failure is reported: the parent owns FormatDriveError, which turns a
    /// DriveException into the sentence the user reads and records the kind the alert strip's
    /// remedy is chosen from (docs/archive/PLAN-UX-ROUND-4.md Y3).
    /// </summary>
    private readonly Action<string, Exception> _reportFailure;

    /// <summary>Asks the user a yes/no question: discard unsaved edits, or overwrite a remote change.</summary>
    private readonly Func<string, Task<bool>> _confirm;

    /// <summary>Told the remote path of every file the editor saved, so the listing can show the new size and date.</summary>
    private readonly Func<string, Task> _onFileSaved;

    private ITextFilePreviewLoader? _previewLoader;
    private IImageFilePreviewLoader? _imagePreviewLoader;
    private IPdfFilePreviewLoader? _pdfPreviewLoader;
    private CancellationTokenSource? _previewCts;

    private bool _isViewerVisible;
    private bool _isViewerLoading;
    private string _viewerTitle = Localizer.Instance.T(StringKeys.Viewer.Title);
    private string _viewerPath = string.Empty;
    private string _viewerText = string.Empty;
    private string _viewerNote = string.Empty;
    private byte[]? _viewerImageBytes;
    private IReadOnlyList<byte[]>? _viewerPdfPages;
    private double _viewerZoom;

    // The text editor (docs/ARCHITECTURE.md, "In-app viewer"). _viewerItem is the remote file as last
    // seen: the row it was opened from, then whatever each save listed afterwards.
    private DriveItem? _viewerItem;
    private string _viewerEncoding = string.Empty;
    private bool _isViewerTextEditable;
    private bool _isEditing;
    private bool _isSaving;
    private string _editorText = string.Empty;

    internal FilePreviewViewModel(
        AppSettingsService settings,
        StatusSurface status,
        ITextFilePreviewLoader? previewLoader,
        IImageFilePreviewLoader? imagePreviewLoader,
        IPdfFilePreviewLoader? pdfPreviewLoader,
        Action<string, Exception> reportFailure,
        Action<Exception> onError,
        Func<string, Task<bool>>? confirm = null,
        Func<string, Task>? onFileSaved = null)
    {
        _settings = settings;
        _status = status;
        _reportFailure = reportFailure;
        _confirm = confirm ?? (_ => Task.FromResult(true));
        _onFileSaved = onFileSaved ?? (_ => Task.CompletedTask);
        _previewLoader = previewLoader;
        _imagePreviewLoader = imagePreviewLoader;
        _pdfPreviewLoader = pdfPreviewLoader;
        _viewerZoom = settings.Load().ViewerZoomOrDefault();

        CloseViewerCommand = new AsyncCommand(() => CloseAsync(), onError: onError);
        EditCommand = new AsyncCommand(StartEditingAsync, () => CanEditViewerText, onError: onError);
        SaveCommand = new AsyncCommand(SaveAsync, () => HasUnsavedChanges && !IsSaving, onError: onError);
        StopEditingCommand = new AsyncCommand(StopEditingAsync, () => IsEditing && !IsSaving, onError: onError);
    }

    public AsyncCommand CloseViewerCommand { get; }

    /// <summary>Turns the open text file into an editable one.</summary>
    public AsyncCommand EditCommand { get; }

    /// <summary>Uploads the edited text over the remote file (Ctrl+S).</summary>
    public AsyncCommand SaveCommand { get; }

    /// <summary>Back to read-only, asking first when there are unsaved changes (Escape).</summary>
    public AsyncCommand StopEditingCommand { get; }

    /// <summary>Whether any loader is configured at all — nothing can be shown without one.</summary>
    public bool CanShowAnything => _previewLoader is not null || _imagePreviewLoader is not null || _pdfPreviewLoader is not null;

    /// <summary>Switching browser account swaps all three loaders at once.</summary>
    public void SetLoaders(ITextFilePreviewLoader? text, IImageFilePreviewLoader? image, IPdfFilePreviewLoader? pdf)
    {
        _previewLoader = text;
        _imagePreviewLoader = image;
        _pdfPreviewLoader = pdf;
    }

    /// <summary>Re-renders the placeholder title after a language change (docs/archive/PLAN-UX-ROUND-4.md Y7).</summary>
    public void OnLanguageChanged()
    {
        if (!IsViewerVisible)
        {
            ViewerTitle = Localizer.Instance.T(StringKeys.Viewer.Title);
        }

        OnAllPropertiesChanged();
    }

    public string ViewerText
    {
        get => _viewerText;
        private set
        {
            if (SetProperty(ref _viewerText, value))
            {
                OnPropertyChanged(nameof(HasViewerText));
                OnPropertyChanged(nameof(EditorNewLine));
                OnEditorStateChanged();
            }
        }
    }

    /// <summary>
    /// The previewed image's raw bytes, undecoded — decoding is a view concern (view models never
    /// touch Avalonia types, AGENTS.md), so the view turns this into a <c>Bitmap</c> via
    /// <c>Views.Converters.BytesToBitmapConverter</c>.
    /// </summary>
    public byte[]? ViewerImageBytes
    {
        get => _viewerImageBytes;
        private set
        {
            if (SetProperty(ref _viewerImageBytes, value))
            {
                OnPropertyChanged(nameof(HasViewerImage));
                OnPropertyChanged(nameof(HasViewerZoomableContent));
            }
        }
    }

    /// <summary>
    /// One PNG-encoded bitmap per rendered PDF page, undecoded for the same reason as
    /// <see cref="ViewerImageBytes"/> — the View decodes each entry with the same
    /// <c>BytesToBitmapConverter</c>.
    /// </summary>
    public IReadOnlyList<byte[]>? ViewerPdfPages
    {
        get => _viewerPdfPages;
        private set
        {
            if (SetProperty(ref _viewerPdfPages, value))
            {
                OnPropertyChanged(nameof(HasViewerPdf));
                OnPropertyChanged(nameof(HasViewerZoomableContent));
            }
        }
    }

    public string ViewerTitle
    {
        get => _viewerTitle;
        private set => SetProperty(ref _viewerTitle, value);
    }

    public string ViewerPath
    {
        get => _viewerPath;
        private set => SetProperty(ref _viewerPath, value);
    }

    /// <summary>
    /// The line under the viewer's toolbar: size, encoding, and — when it applies — that what's on
    /// screen is only the beginning of the file. Never silently truncate.
    /// </summary>
    public string ViewerNote
    {
        get => _viewerNote;
        private set => SetProperty(ref _viewerNote, value);
    }

    /// <summary>
    /// The image/PDF viewer's display scale — see <see cref="AppSettings.ViewerZoom"/> for why the
    /// default isn't 1.0. Clamped the same way on every write, not just on load, since the slider
    /// itself is already range-limited but a value set some other way (a future keyboard shortcut,
    /// say) shouldn't be able to hand the view something degenerate.
    /// </summary>
    public double ViewerZoom
    {
        get => _viewerZoom;
        set
        {
            // Not persisted here: AppSettingsService.Update reads settings.json and writes it
            // back, and a slider raises this on every intermediate value of a drag
            // (docs/archive/PLAN-UX-ROUND-4.md Y6). The view commits it when the drag ends, and closing the
            // viewer commits it too, so a zoom set with the keyboard is not lost either.
            SetProperty(ref _viewerZoom, Math.Clamp(value, AppSettings.MinViewerZoom, AppSettings.MaxViewerZoom));
        }
    }

    /// <summary>
    /// Whether the in-app text viewer is open over the listing. The viewer is a panel and not a
    /// separate window so it can't get lost behind the main one, and so closing it needs no
    /// window plumbing in code-behind.
    /// </summary>
    public bool IsViewerVisible
    {
        get => _isViewerVisible;
        private set => SetProperty(ref _isViewerVisible, value);
    }

    public bool IsViewerLoading
    {
        get => _isViewerLoading;
        private set
        {
            if (SetProperty(ref _isViewerLoading, value))
            {
                OnEditorStateChanged();
            }
        }
    }

    public bool HasViewerText => _viewerText.Length > 0;

    public bool HasViewerImage => _viewerImageBytes is { Length: > 0 };

    public bool HasViewerPdf => _viewerPdfPages is { Count: > 0 };

    /// <summary>Whether the zoom control has anything to act on — hidden for the text viewer, which sizes by font instead.</summary>
    public bool HasViewerZoomableContent => HasViewerImage || HasViewerPdf;

    /// <summary>
    /// Whether the Edit button applies: a text file shown in full (a truncated view saved back would
    /// cut the file short), not binary, and a loader that can also save.
    /// </summary>
    public bool CanEditViewerText => _isViewerTextEditable && !_isEditing && !_isViewerLoading;

    /// <summary>The read-only text, for when the editor is not open. An empty file shows neither.</summary>
    public bool ShowsReadOnlyText => HasViewerText && !_isEditing;

    public bool IsEditing
    {
        get => _isEditing;
        private set
        {
            if (SetProperty(ref _isEditing, value))
            {
                OnEditorStateChanged();
            }
        }
    }

    public bool IsSaving
    {
        get => _isSaving;
        private set
        {
            if (SetProperty(ref _isSaving, value))
            {
                OnEditorStateChanged();
            }
        }
    }

    /// <summary>The text in the editor. <see cref="ViewerText"/> stays what the remote file holds.</summary>
    public string EditorText
    {
        get => _editorText;
        set
        {
            if (SetProperty(ref _editorText, value ?? string.Empty))
            {
                OnEditorStateChanged();
            }
        }
    }

    public bool HasUnsavedChanges => _isEditing && !string.Equals(_editorText, _viewerText, StringComparison.Ordinal);

    /// <summary>
    /// What Enter inserts: the file's own line ending, so editing a CRLF file doesn't leave it with
    /// mixed endings.
    /// </summary>
    public string EditorNewLine => _viewerText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private void OnEditorStateChanged()
    {
        OnPropertyChanged(nameof(CanEditViewerText));
        OnPropertyChanged(nameof(ShowsReadOnlyText));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        EditCommand.RaiseCanExecuteChanged();
        SaveCommand.RaiseCanExecuteChanged();
        StopEditingCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Opens the viewer on <paramref name="item"/> — as text or as an image, whichever
    /// <see cref="ImagePreviewPolicy"/>/<see cref="TextPreviewPolicy"/> say it is. Images are
    /// checked first: an image's <see cref="FileKind"/> never also qualifies as text, so the order
    /// only matters for the refusal message when neither policy accepts the file.
    /// </summary>
    public async Task PreviewItemAsync(DriveItem item)
    {
        if (!await ConfirmDiscardEditsAsync())
        {
            return;
        }

        if (!item.IsFolder && FileKindClassifier.Classify(item.Name, isFolder: false) == FileKind.Image && ImagePreviewPolicy.CanPreview(item))
        {
            await PreviewImageAsync(item);
            return;
        }

        if (PdfPreviewPolicy.CanPreview(item))
        {
            await PreviewPdfAsync(item);
            return;
        }

        if (TextPreviewPolicy.CanPreview(item))
        {
            await PreviewTextAsync(item);
            return;
        }

        _status.Set(LocalizedText.Of(
            StringKeys.Status.ViewerUnsupported,
            item.Name,
            TextPreviewPolicy.MaxPreviewBytes / 1024,
            ImagePreviewPolicy.MaxPreviewBytes / (1024 * 1024),
            PdfPreviewPolicy.MaxPreviewBytes / (1024 * 1024)));
        _status.Warn();
    }

    /// <summary>
    /// The text half of <see cref="PreviewItemAsync"/>. The CLI can only download, so this pays for
    /// a real download of the file into a temp folder that the loader deletes again.
    /// </summary>
    private async Task PreviewTextAsync(DriveItem item)
    {
        if (_previewLoader is null)
        {
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerTextUnavailable));
            _status.Warn();
            return;
        }

        var cts = BeginPreview(item);

        try
        {
            var preview = await _previewLoader.LoadAsync(item, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (preview.IsBinary)
            {
                ViewerText = string.Empty;
                ViewerNote = Localizer.Instance.F(StringKeys.Viewer.NotAText, preview.ByteCount.ToString("n0", Localizer.Instance.Culture));
                _status.Set(LocalizedText.Of(StringKeys.Status.ViewerNotAText, item.Name));
                _status.Warn();
                return;
            }

            ViewerText = preview.Text;
            ViewerNote = FormatViewerNote(preview);
            _viewerItem = item;
            _viewerEncoding = preview.EncodingName;
            _isViewerTextEditable = !preview.IsTruncated && _previewLoader is ITextFileSaver;
            OnEditorStateChanged();
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerShowing, item.Name));
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed; whoever did that already owns the panel's state.
        }
        catch (InvalidOperationException ex)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerOpenFailed);
            _reportFailure(item.Path, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerReadFailed);
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerError, item.Name, ex.DescribeForUser().Render()));
            _status.Warn();
        }
        finally
        {
            EndPreview(cts);
        }
    }

    private async Task PreviewImageAsync(DriveItem item)
    {
        if (_imagePreviewLoader is null)
        {
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerImageUnavailable));
            _status.Warn();
            return;
        }

        var cts = BeginPreview(item);

        try
        {
            var preview = await _imagePreviewLoader.LoadAsync(item, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            ViewerImageBytes = preview.Bytes;
            ViewerNote = Localizer.Instance.F(StringKeys.Viewer.NoteBytes, preview.ByteCount.ToString("n0", Localizer.Instance.Culture));
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerShowing, item.Name));
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed; whoever did that already owns the panel's state.
        }
        catch (InvalidOperationException ex)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerOpenFailed);
            _reportFailure(item.Path, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerReadFailed);
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerError, item.Name, ex.DescribeForUser().Render()));
            _status.Warn();
        }
        finally
        {
            EndPreview(cts);
        }
    }

    private async Task PreviewPdfAsync(DriveItem item)
    {
        if (_pdfPreviewLoader is null)
        {
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerPdfUnavailable));
            _status.Warn();
            return;
        }

        var cts = BeginPreview(item);

        try
        {
            var preview = await _pdfPreviewLoader.LoadAsync(item, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            ViewerPdfPages = preview.Pages;
            ViewerNote = preview.Pages.Count < preview.TotalPageCount
                ? Localizer.Instance.F(StringKeys.Viewer.NotePages, preview.Pages.Count, preview.TotalPageCount)
                : Loc.Plural(StringKeys.Viewer.NotePageCount, preview.TotalPageCount);
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerShowing, item.Name));
        }
        catch (OperationCanceledException)
        {
            // Superseded or closed; whoever did that already owns the panel's state.
        }
        catch (InvalidOperationException ex)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerOpenFailed);
            _reportFailure(item.Path, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ViewerNote = Localizer.Instance.T(StringKeys.Status.ViewerReadFailed);
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerError, item.Name, ex.DescribeForUser().Render()));
            _status.Warn();
        }
        finally
        {
            EndPreview(cts);
        }
    }

    /// <summary>
    /// Shared setup for both preview flows: supersede any in-flight download and reset the panel to
    /// a clean loading state for <paramref name="item"/>, clearing whichever content type the
    /// previous preview left behind.
    /// </summary>
    private CancellationTokenSource BeginPreview(DriveItem item)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        ResetEditor();
        IsViewerVisible = true;
        IsViewerLoading = true;
        ViewerTitle = item.Name;
        ViewerPath = item.Path;
        ViewerText = string.Empty;
        ViewerImageBytes = null;
        ViewerPdfPages = null;
        ViewerNote = Localizer.Instance.T(StringKeys.Viewer.NoteDownloading);
        _status.Set(LocalizedText.Of(StringKeys.Status.ViewerOpening, item.Name));
        return cts;
    }

    private void EndPreview(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_previewCts, cts))
        {
            IsViewerLoading = false;
            _previewCts = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// Closes the viewer: its own close button and Escape, and every way of going somewhere else
    /// (another folder, another provider, another page), so it never stays over a listing the user
    /// moved away from. False when there were unsaved edits the user chose to keep; the caller
    /// then stays where it is.
    /// </summary>
    public async Task<bool> CloseAsync()
    {
        if (!IsViewerVisible)
        {
            return true;
        }

        if (!await ConfirmDiscardEditsAsync())
        {
            return false;
        }

        CommitViewerZoom();
        ResetEditor();

        _previewCts?.Cancel();
        IsViewerVisible = false;
        IsViewerLoading = false;
        ViewerImageBytes = null;
        ViewerPdfPages = null;
        ViewerText = string.Empty;
        ViewerNote = string.Empty;
        return true;
    }

    private Task StartEditingAsync()
    {
        EditorText = ViewerText;
        IsEditing = true;
        return Task.CompletedTask;
    }

    private async Task StopEditingAsync()
    {
        if (!await ConfirmDiscardEditsAsync())
        {
            return;
        }

        IsEditing = false;
        EditorText = string.Empty;
    }

    /// <summary>
    /// Saves, and when the remote file changed since it was opened, asks before overwriting it: the
    /// other version would be lost (Proton keeps it as an older revision, but not every provider
    /// does). The editor stays open afterwards, on the saved text.
    /// </summary>
    private async Task SaveAsync()
    {
        if (_previewLoader is not ITextFileSaver saver || _viewerItem is not { } item)
        {
            return;
        }

        var text = EditorText;
        IsSaving = true;
        _status.Set(LocalizedText.Of(StringKeys.Status.ViewerSaving, item.Name));
        try
        {
            var result = await saver.SaveAsync(item, text, _viewerEncoding, overwriteRemoteChanges: false);
            if (result.Outcome == TextFileSaveOutcome.ChangedRemotely)
            {
                var question = result.Current is null
                    ? Localizer.Instance.F(StringKeys.Viewer.ConfirmRecreate, item.Name)
                    : Localizer.Instance.F(StringKeys.Viewer.ConfirmOverwrite, item.Name);
                if (!await _confirm(question))
                {
                    _status.Set(LocalizedText.Of(StringKeys.Status.ViewerSaveCancelled, item.Name));
                    return;
                }

                result = await saver.SaveAsync(item, text, _viewerEncoding, overwriteRemoteChanges: true);
            }

            // Another file may have been opened while this one was uploading; the result is still
            // this file's, but the panel no longer is.
            if (!ReferenceEquals(_viewerItem, item))
            {
                return;
            }

            _viewerItem = result.Current ?? item;
            ViewerText = text;
            ViewerNote = FormatViewerNote(new TextFilePreview(item.Path, item.Name, text,
                TextFilePreviewService.CountLines(text), result.ByteCount, IsTruncated: false, IsBinary: false, _viewerEncoding));
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerSaved, item.Name));
            await _onFileSaved(item.Path);
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException ex)
        {
            _reportFailure(item.Path, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Set(LocalizedText.Of(StringKeys.Status.ViewerSaveFailed, item.Name, ex.DescribeForUser().Render()));
            _status.Warn();
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>Whether the current provider's loader can write files, which a new text file needs.</summary>
    public bool CanCreateTextFiles => _previewLoader is ITextFileSaver;

    /// <summary>
    /// Creates an empty text file in <paramref name="parentPath"/> and opens it straight in the
    /// editor. There is nothing to download, so the viewer is filled in directly. False when
    /// nothing was created: unsaved edits kept, no saver, or a failure, which is reported.
    /// </summary>
    public async Task<bool> CreateAndEditAsync(string parentPath, string name)
    {
        if (_previewLoader is not ITextFileSaver saver || !await CloseAsync())
        {
            return false;
        }

        _status.Set(LocalizedText.Of(StringKeys.Status.NewTextFileProgress, name, parentPath));
        DriveItem item;
        try
        {
            item = await saver.CreateAsync(parentPath, name);
        }
        catch (InvalidOperationException ex)
        {
            _reportFailure(parentPath, ex);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Set(LocalizedText.Of(StringKeys.Status.NewTextFileFailed, name, ex.DescribeForUser().Render()));
            _status.Warn();
            return false;
        }

        ResetEditor();
        IsViewerVisible = true;
        ViewerTitle = item.Name;
        ViewerPath = item.Path;
        ViewerImageBytes = null;
        ViewerPdfPages = null;
        ViewerText = string.Empty;
        _viewerItem = item;
        _viewerEncoding = "UTF-8";
        _isViewerTextEditable = true;
        ViewerNote = FormatViewerNote(new TextFilePreview(item.Path, item.Name, string.Empty, 0, 0, IsTruncated: false, IsBinary: false, _viewerEncoding));
        await StartEditingAsync();
        _status.Set(LocalizedText.Of(StringKeys.Status.NewTextFileDone, item.Name, parentPath));
        return true;
    }

    /// <summary>
    /// True when there is nothing to lose, or the user agreed to lose it. Every way out of the
    /// editor goes through here: closing, opening another file, and leaving edit mode.
    /// </summary>
    public async Task<bool> ConfirmDiscardEditsAsync()
        => !HasUnsavedChanges
           || await _confirm(Localizer.Instance.F(StringKeys.Viewer.ConfirmDiscard, ViewerTitle));

    private void ResetEditor()
    {
        _viewerItem = null;
        _viewerEncoding = string.Empty;
        _isViewerTextEditable = false;
        IsEditing = false;
        EditorText = string.Empty;
        OnEditorStateChanged();
    }

    /// <summary>Writes the zoom once, when the gesture that changed it ends. See <see cref="ViewerZoom"/>.</summary>
    public void CommitViewerZoom()
        => _settings.Update(s => s.ViewerZoom = _viewerZoom);


    private static string FormatViewerNote(TextFilePreview preview)
    {
        // "más de" when the read stopped at the byte limit: ByteCount is what was read, not the
        // file's size, and printing it as the size would be a lie of exactly one byte.
        var localizer = Localizer.Instance;
        var size = preview.ByteCount > TextPreviewPolicy.MaxPreviewBytes
            ? localizer.F(StringKeys.Viewer.NoteMoreThan, TextPreviewPolicy.MaxPreviewBytes.ToString("n0", localizer.Culture))
            : localizer.F(StringKeys.Viewer.NoteBytes, preview.ByteCount.ToString("n0", localizer.Culture));
        var note = localizer.F(StringKeys.Viewer.NoteText, preview.LineCount.ToString("n0", localizer.Culture), size, preview.EncodingName);
        return preview.IsTruncated
            ? note + localizer.T(StringKeys.Viewer.NoteTruncated)
            : note;
    }
}
