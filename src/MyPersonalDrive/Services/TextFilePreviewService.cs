using System.IO;
using System.Text;
using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Services;

/// <summary>
/// Loads the contents of a remote plain-text file for the in-app viewer. Kept behind an interface
/// so view-model tests can hand back canned text without a CLI or a filesystem.
/// </summary>
public interface ITextFilePreviewLoader
{
    Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default);
}

/// <summary>
/// Writes edited text back over a remote file. A separate interface rather than a second method on
/// <see cref="ITextFilePreviewLoader"/>: a loader that cannot save simply leaves the viewer
/// read-only, and the many read-only test fakes don't have to grow a method they never use.
/// </summary>
public interface ITextFileSaver
{
    /// <param name="opened">The remote file as it was when the editor loaded it.</param>
    /// <param name="text">The full edited text.</param>
    /// <param name="encodingName">The encoding the file was read with (<see cref="TextFilePreview.EncodingName"/>); it is written back the same way.</param>
    /// <param name="overwriteRemoteChanges">
    /// False checks the remote file first and refuses with <see cref="TextFileSaveOutcome.ChangedRemotely"/>
    /// when it is no longer the version that was opened. True skips that check: the user already chose.
    /// </param>
    Task<TextFileSaveResult> SaveAsync(DriveItem opened, string text, string encodingName, bool overwriteRemoteChanges, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates an empty file named <paramref name="name"/> in <paramref name="parentPath"/> and returns
    /// it as listed. Refuses when anything of that name is already there, instead of replacing it.
    /// </summary>
    Task<DriveItem> CreateAsync(string parentPath, string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// The real loader: the CLI has no "read a file" command, only <c>filesystem download</c>, so a
/// preview is a download into a private temp folder, a bounded read, and a delete. Nothing is left
/// under the user's own folders — a preview is not a download, and must not look like one on disk.
///
/// This is a service and not view-model code precisely because it touches the filesystem
/// (AGENTS.md: view models never do).
/// </summary>
public sealed class TextFilePreviewService : ITextFilePreviewLoader, ITextFileSaver
{
    private readonly IDriveOperations _operations;
    private readonly string _tempRoot;

    public TextFilePreviewService(IDriveOperations operations, string? tempRoot = null)
    {
        _operations = operations;
        _tempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "MyPersonalDrive", "preview");
    }

    public async Task<TextFilePreview> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
    {
        if (item.IsFolder)
        {
            throw new LocalizedInvalidOperationException(
                "Folders have no text to preview.",
                LocalizedText.Of(StringKeys.Error.PreviewFolderHasNoText));
        }

        var directory = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await _operations.DownloadFileAsync(item.Path, directory, cancellationToken);

            // The CLI names the download after the remote node, but don't rely on that being
            // byte-identical: the folder is ours and holds exactly one file, so if the expected
            // name isn't there, whatever landed is the file.
            var downloadedPath = Path.Combine(directory, item.Name);
            if (!File.Exists(downloadedPath))
            {
                downloadedPath = Directory.EnumerateFiles(directory).FirstOrDefault()
                    ?? throw new LocalizedIOException(
                        $"The CLI reported success but downloaded nothing for '{item.Name}'.",
                        LocalizedText.Of(StringKeys.Error.CliNothingDownloaded, item.Name));
            }

            return Read(downloadedPath, item.Path, item.Name);
        }
        finally
        {
            // Best effort: a temp folder we couldn't delete must not turn a working preview into an
            // error. The OS reclaims it, and the next preview uses a fresh GUID either way.
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Writes the text to a private temp file named like the remote one and uploads it over it, with
    /// the same temp-folder discipline as <see cref="LoadAsync"/>. Unless told to overwrite, the
    /// parent folder is listed first and the save refused if the file is no longer the version that
    /// was opened: replacing it would silently drop whatever changed it. The folder is listed again
    /// afterwards, so the next save compares against this upload and not against the original.
    /// </summary>
    public async Task<TextFileSaveResult> SaveAsync(DriveItem opened, string text, string encodingName, bool overwriteRemoteChanges, CancellationToken cancellationToken = default)
    {
        // Before any remote call: a text that can't be written back must not cost a listing first.
        var bytes = Encode(text, encodingName);
        var parent = ParentOf(opened.Path);

        if (!overwriteRemoteChanges)
        {
            var current = await FindAsync(parent, opened.Name, cancellationToken);
            if (current is null || !IsSameVersion(opened, current))
            {
                return new TextFileSaveResult(TextFileSaveOutcome.ChangedRemotely, current, 0);
            }
        }

        var directory = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var localPath = Path.Combine(directory, opened.Name);
            await File.WriteAllBytesAsync(localPath, bytes, cancellationToken);
            await _operations.UploadFilesAsync([localPath], parent, UploadConflictStrategy.Replace, cancellationToken);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var saved = await FindAsync(parent, opened.Name, cancellationToken);
        return new TextFileSaveResult(TextFileSaveOutcome.Saved, saved, bytes.Length);
    }

    /// <summary>
    /// An empty upload. The folder is listed first so an existing item is refused by name rather
    /// than left to the upload: Skip is still the strategy, so a file that appears between the
    /// listing and the upload is never overwritten. Compared ignoring case, because some providers
    /// (OneDrive) treat names that way and would otherwise answer with the other file.
    /// </summary>
    public async Task<DriveItem> CreateAsync(string parentPath, string name, CancellationToken cancellationToken = default)
    {
        var existing = await _operations.ListFolderAsync(parentPath, cancellationToken);
        if (existing.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LocalizedInvalidOperationException(
                $"There is already an item named '{name}' in {parentPath}.",
                LocalizedText.Of(StringKeys.Error.TextCreateExists, name));
        }

        var directory = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var localPath = Path.Combine(directory, name);
            await File.WriteAllBytesAsync(localPath, [], cancellationToken);
            await _operations.UploadFilesAsync([localPath], parentPath, UploadConflictStrategy.Skip, cancellationToken);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return await FindAsync(parentPath, name, cancellationToken)
            ?? throw new LocalizedIOException(
                $"'{name}' was uploaded but is not listed in {parentPath}.",
                LocalizedText.Of(StringKeys.Error.TextCreateNotListed, name));
    }

    private async Task<DriveItem?> FindAsync(string parent, string name, CancellationToken cancellationToken)
        => (await _operations.ListFolderAsync(parent, cancellationToken))
            .FirstOrDefault(item => !item.IsFolder && string.Equals(item.Name, name, StringComparison.Ordinal));

    /// <summary>
    /// The content hash when both listings have one: it changes exactly when the content does.
    /// Otherwise size and modification time, which every provider reports.
    /// </summary>
    internal static bool IsSameVersion(DriveItem opened, DriveItem current)
        => opened.ContentHash is not null && current.ContentHash is not null
            ? string.Equals(opened.ContentHash, current.ContentHash, StringComparison.OrdinalIgnoreCase)
            : opened.Size == current.Size && opened.ModifiedAt == current.ModifiedAt;

    /// <summary>
    /// Back in the encoding it was read with (<see cref="Decode"/>), so saving never re-encodes a
    /// file behind the user's back. A Latin-1 file can't hold a character past U+00FF; writing one
    /// would replace it with '?', so that save is refused instead.
    /// </summary>
    internal static byte[] Encode(string text, string encodingName)
    {
        if (encodingName == "Latin-1")
        {
            var unencodable = text.FirstOrDefault(c => c > 'ÿ');
            if (unencodable != default)
            {
                throw new LocalizedInvalidOperationException(
                    $"'{unencodable}' cannot be stored in a Latin-1 file.",
                    LocalizedText.Of(StringKeys.Error.TextSaveNotLatin1, unencodable.ToString()));
            }

            return Encoding.Latin1.GetBytes(text);
        }

        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
    }

    private static string ParentOf(string remotePath)
    {
        var slash = remotePath.LastIndexOf('/');
        return slash <= 0 ? "/" : remotePath[..slash];
    }

    /// <summary>
    /// Reads at most <see cref="TextPreviewPolicy.MaxPreviewBytes"/> from the downloaded file and
    /// decodes it. Internal so the reading half can be tested without a download.
    /// </summary>
    internal static TextFilePreview Read(string localPath, string remotePath, string name)
    {
        // One byte past the limit, purely to learn whether there was more.
        var buffer = new byte[TextPreviewPolicy.MaxPreviewBytes + 1];
        int read;
        using (var stream = File.OpenRead(localPath))
        {
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }

        var truncatedByBytes = read > TextPreviewPolicy.MaxPreviewBytes;
        var length = truncatedByBytes ? (int)TextPreviewPolicy.MaxPreviewBytes : read;
        var bytes = buffer.AsSpan(0, length);

        // A NUL byte anywhere in what we read means this isn't text, whatever the extension said.
        if (bytes.IndexOf((byte)0) >= 0)
        {
            return new TextFilePreview(remotePath, name, string.Empty, 0, read, truncatedByBytes, IsBinary: true, "binary");
        }

        if (truncatedByBytes)
        {
            // Cutting mid-character would make strict UTF-8 decoding fail for the whole file and
            // send it down the Latin-1 path, mojibake and all. Drop the partial sequence instead.
            bytes = bytes[..TrimPartialUtf8Sequence(bytes)];
        }

        var (text, encodingName) = Decode(bytes);
        var (shown, truncatedByLines) = LimitLines(text);
        return new TextFilePreview(
            remotePath,
            name,
            shown,
            CountLines(shown),
            read,
            truncatedByBytes || truncatedByLines,
            IsBinary: false,
            encodingName);
    }

    /// <summary>
    /// UTF-8 first and strictly: a file that decodes as UTF-8 is UTF-8. Only when it doesn't does
    /// Latin-1 take over, which never fails and so must never go first — it would happily turn a
    /// valid UTF-8 "ñ" into two characters.
    /// </summary>
    private static (string Text, string EncodingName) Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1.GetString(bytes), "Latin-1");
        }
    }

    /// <summary>
    /// The length to keep so the span doesn't end inside a multi-byte UTF-8 character. Walks back
    /// over trailing continuation bytes (10xxxxxx) to find the lead byte that started that run,
    /// then checks whether the lead byte's own length declaration is satisfied by the continuation
    /// bytes actually present — a completed character (the cut landed exactly on a boundary) is
    /// left alone; an interrupted one is dropped starting at its lead byte.
    /// </summary>
    private static int TrimPartialUtf8Sequence(ReadOnlySpan<byte> bytes)
    {
        var length = bytes.Length;
        if (length == 0)
        {
            return 0;
        }

        // Walk back from the end over continuation bytes (10xxxxxx) to the byte that started this
        // last character — at most three of them, since no UTF-8 character has more.
        var leadIndex = length - 1;
        var continuationBytes = 0;
        while (leadIndex >= 0 && continuationBytes < 3 && (bytes[leadIndex] & 0xC0) == 0x80)
        {
            leadIndex--;
            continuationBytes++;
        }

        if (leadIndex < 0)
        {
            // Nothing but continuation bytes in the whole span: no lead byte in view at all.
            return 0;
        }

        var leadByte = bytes[leadIndex];
        var expectedLength =
            (leadByte & 0x80) == 0x00 ? 1 :       // 0xxxxxxx
            (leadByte & 0xE0) == 0xC0 ? 2 :       // 110xxxxx
            (leadByte & 0xF0) == 0xE0 ? 3 :       // 1110xxxx
            (leadByte & 0xF8) == 0xF0 ? 4 :       // 11110xxx
            -1;                                    // not a valid lead byte at all

        // Bytes from the lead byte through the end of the span, i.e. how many of the character's
        // declared length are actually present.
        var actualLength = length - leadIndex;

        // A complete character reaches exactly to the end of the span: keep the whole thing.
        // Anything else — an invalid lead byte, or one whose declared length isn't fully backed by
        // continuation bytes — is cut short, so drop it starting at the lead byte.
        return expectedLength == actualLength ? length : leadIndex;
    }

    private static (string Text, bool Truncated) LimitLines(string text)
    {
        var index = 0;
        for (var line = 0; line < TextPreviewPolicy.MaxPreviewLines; line++)
        {
            var next = text.IndexOf('\n', index);
            if (next < 0)
            {
                return (text, false);
            }

            index = next + 1;
        }

        // `index` sits just past the newline that ended the last line we keep; drop that newline so
        // the viewer's own "truncated" note doesn't follow a blank line.
        return (text[..(index - 1)], true);
    }

    internal static int CountLines(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var lines = 0;
        foreach (var c in text)
        {
            if (c == '\n')
            {
                lines++;
            }
        }

        // A trailing newline ends the last line rather than starting an empty one: "a\nb\n" is two
        // lines, not three.
        return text[^1] == '\n' ? lines : lines + 1;
    }
}
