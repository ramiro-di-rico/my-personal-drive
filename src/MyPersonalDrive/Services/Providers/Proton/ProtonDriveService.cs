using System.Text.Json;
using MyPersonalDrive.Models;

using MyPersonalDrive.Services.Localization;

namespace MyPersonalDrive.Services.Providers.Proton;

public sealed class ProtonDriveService
{
    private readonly IProtonDriveCliExecutor _executor;
    private readonly bool _strictListingParsing;

    public ProtonDriveService(IProtonDriveCliExecutor executor, bool strictListingParsing = false)
    {
        _executor = executor;
        _strictListingParsing = strictListingParsing;
        _executor.CommandStarted += (_, args) => CommandStarted?.Invoke(this, args);
        _executor.CommandOutput += (_, args) => CommandOutput?.Invoke(this, args);
        _executor.CommandFinished += (_, args) => CommandFinished?.Invoke(this, args);
    }

    public event EventHandler<CliCommandStartedEventArgs>? CommandStarted;
    public event EventHandler<CliCommandOutputEventArgs>? CommandOutput;
    public event EventHandler<CliCommandFinishedEventArgs>? CommandFinished;

    /// <summary>
    /// See <see cref="IProtonDriveCliExecutor.ResetRemoteCacheAsync"/>. Exposed here because the
    /// scanner holds a service, not an executor, and it is the scanner that knows when a fresh view
    /// of the remote tree is required.
    /// </summary>
    public Task ResetRemoteCacheAsync(CancellationToken cancellationToken = default)
        => _executor.ResetRemoteCacheAsync(cancellationToken);

    /// <summary>
    /// Raised when the JSON listing parser fell back to the best-effort text parser, or when
    /// an unrecognized-but-valid JSON shape was encountered. Surfaced to the UI so silent
    /// mis-parses are visible instead of just producing a wrong-looking listing.
    /// </summary>
    public event EventHandler<string>? ListingParseWarning;

    public async Task<IReadOnlyList<DriveItem>> LoadFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        var output = await _executor.ExecuteAsync(["filesystem", "list", "--json", path], cancellationToken);
        return ParseListing(output, path);
    }

    /// <summary>
    /// The version string the CLI reports for itself. Captured from a real binary:
    ///
    /// <code>
    /// $ proton-drive --version
    /// Proton Drive CLI cli-drive@0.6.0+f8e16aac
    /// Proton Drive SDK js@0.19.2+f8e16aac
    /// </code>
    ///
    /// Only the first non-empty line is returned — the second is the bundled SDK's version, which
    /// is not what "which CLI am I running" means. The line is left unparsed on purpose: the app
    /// only displays it, and splitting `cli-drive@0.6.0+f8e16aac` into fields would invent a
    /// format contract the CLI has not promised. Returns null when the CLI printed nothing.
    /// </summary>
    public async Task<string?> GetCliVersionAsync(CancellationToken cancellationToken = default)
    {
        var output = await _executor.ExecuteAsync(["--version"], cancellationToken);
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return null;
    }

    public Task AuthenticateAsync(CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(["auth", "login"], cancellationToken, timeout: Timeout.InfiniteTimeSpan);

    public Task LogoutAsync(CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(["auth", "logout"], cancellationToken);

    /// <summary>
    /// Total size of everything under <paramref name="path"/>, trashed items included
    /// (`filesystem size --json`, verified against cli-drive 0.8: <c>{"size":N,"numberOfDescendants":M}</c>).
    /// It walks the whole tree, so it is slow on a large drive — callers should not poll it.
    /// </summary>
    public async Task<long> GetTotalSizeAsync(string path, CancellationToken cancellationToken = default)
    {
        var output = await _executor.ExecuteAsync(["filesystem", "size", "--json", path], cancellationToken);
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(trimmed);
                if (document.RootElement.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes))
                {
                    return bytes;
                }
            }
            catch (System.Text.Json.JsonException)
            {
            }
        }

        throw new InvalidOperationException("The Proton Drive CLI returned no size for the folder.");
    }

    public Task<IReadOnlyList<DriveItem>> GetChildrenAsync(string path, CancellationToken cancellationToken = default)
        => LoadFolderAsync(path, cancellationToken);

    public async Task DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken = default)
    {
        await _executor.ExecuteAsync(["filesystem", "download", path, localFolder], cancellationToken);
        RestoreDownloadedName(path, localFolder);
    }

    /// <summary>
    /// One `filesystem download --json` for every path. See <see cref="RunBatchAsync"/> for how its
    /// outcome is read; the failure names it reports are node names, so a path is matched by its
    /// last segment, unescaped.
    /// </summary>
    public async Task<IReadOnlyList<FileTransferResult>> DownloadBatchAsync(IReadOnlyList<string> paths, string localFolder, CancellationToken cancellationToken = default)
    {
        List<string> arguments = ["filesystem", "download", "--json", .. paths, localFolder];
        var results = await RunBatchAsync(arguments, paths, NodeNameOf, path => DownloadFileAsync(path, localFolder, cancellationToken), cancellationToken);
        foreach (var result in results.Where(r => r.Succeeded))
        {
            RestoreDownloadedName(result.Path, localFolder);
        }

        return results;
    }

    public Task TrashItemAsync(string path, CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(["filesystem", "trash", path], cancellationToken);

    public Task RenameItemAsync(string path, string newName, CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(["filesystem", "rename", path, newName], cancellationToken);

    public Task CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default)
        => _executor.ExecuteAsync(["filesystem", "create-folder", parentPath, name], cancellationToken);

    /// <summary>
    /// Moves nodes into another folder, keeping their names. Per docs/archive/PLAN-LOCAL-SYNC.md
    /// Appendix A #3/#8 this preserves each node's <c>uid</c> (only <c>parentUid</c> changes),
    /// which is what makes a remote move a single cheap call instead of copy+trash. The CLI
    /// takes the target parent folder last, after one or more source paths.
    /// </summary>
    public Task MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            throw new ArgumentException("At least one source path is required.", nameof(paths));
        }

        var arguments = new List<string> { "filesystem", "move" };
        arguments.AddRange(paths);
        arguments.Add(targetParentPath);
        return _executor.ExecuteAsync(arguments, cancellationToken);
    }

    public Task MoveItemAsync(string path, string targetParentPath, CancellationToken cancellationToken = default)
        => MoveItemsAsync([path], targetParentPath, cancellationToken);

    public Task CopyItemAsync(string sourcePath, string targetParentPath, string? newName = null, CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "filesystem", "copy" };
        if (!string.IsNullOrEmpty(newName))
        {
            arguments.Add("-n");
            arguments.Add(newName);
        }

        arguments.Add(sourcePath);
        arguments.Add(targetParentPath);
        return _executor.ExecuteAsync(arguments, cancellationToken);
    }

    public Task UploadFilesAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
    {
        if (localPaths.FirstOrDefault(HasBraceExpansion) is { } unsafePath)
        {
            throw BraceExpansionError(unsafePath);
        }

        return _executor.ExecuteAsync(UploadArguments(localPaths, parentPath, strategy, json: false), cancellationToken);
    }

    /// <summary>
    /// One `filesystem upload --json` for every file. See <see cref="RunBatchAsync"/>. A path the CLI
    /// would brace-expand (see <see cref="HasBraceExpansion"/>) fails on its own and stays out of the call.
    /// </summary>
    public async Task<IReadOnlyList<FileTransferResult>> UploadBatchAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
    {
        var uploadable = localPaths.Where(path => !HasBraceExpansion(path)).ToList();
        var uploaded = uploadable.Count == 0
            ? []
            : await RunBatchAsync(
                UploadArguments(uploadable, parentPath, strategy, json: true),
                uploadable,
                Path.GetFileName,
                path => UploadFilesAsync([path], parentPath, strategy, cancellationToken),
                cancellationToken);

        var byPath = uploaded.ToDictionary(result => result.Path, StringComparer.Ordinal);
        return localPaths
            .Select(path => byPath.TryGetValue(path, out var result) ? result : new FileTransferResult(path, BraceExpansionError(path).Message))
            .ToList();
    }

    private static List<string> UploadArguments(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy, bool json)
    {
        var arguments = new List<string> { "filesystem", "upload" };
        // `--json` only works after the subcommand; before the command group the CLI rejects it as
        // `Command not found: --json filesystem` (docs/archive/PLAN-LOCAL-SYNC.md Appendix A #18).
        if (json)
        {
            arguments.Add("--json");
        }

        // cli-drive 0.8.0 replaced the single `-c STRATEGY` flag this used to send with two
        // separate ones, `-f`/`--file-conflict-strategy` and `-d`/`--folder-conflict-strategy`,
        // and renamed "keep-both" to "rename" ("filesystem upload --help", verified against a
        // real 0.8.0 install). The old `-c` is now simply unrecognized, which made every upload
        // that specified a strategy fail outright — including this app's own default
        // Replace-strategy retry for a plain changed-file upload (SyncExecutor.UploadFileAsync),
        // so this wasn't limited to conflict resolution. This app has no reason to resolve files
        // and folders differently, so the same value is sent for both flags.
        var strategyValue = strategy switch
        {
            UploadConflictStrategy.KeepBoth => "rename",
            UploadConflictStrategy.Replace => "replace",
            UploadConflictStrategy.Skip => "skip",
            _ => null
        };

        if (strategyValue is not null)
        {
            arguments.Add("-f");
            arguments.Add(strategyValue);
            arguments.Add("-d");
            arguments.Add(strategyValue);
        }

        arguments.AddRange(localPaths.Select(EscapeLocalPathForGlob));
        arguments.Add(parentPath);
        return arguments;
    }

    /// <summary>
    /// `filesystem upload` reads each local path as a glob pattern (docs/archive/PLAN-LOCAL-SYNC.md
    /// Appendix A #19): <c>a[859].txt</c> matches nothing and fails, and <c>w*.txt</c> uploads every
    /// sibling it matches as well as itself. Wrapping each metacharacter in a one-character class
    /// makes it literal — the one escape that works; a backslash does not. A lone <c>]</c>,
    /// <c>!</c> and parentheses are already literal and left alone.
    /// </summary>
    internal static string EscapeLocalPathForGlob(string localPath)
    {
        if (localPath.IndexOfAny(['[', '*', '?']) < 0)
        {
            return localPath;
        }

        var escaped = new System.Text.StringBuilder(localPath.Length + 8);
        foreach (var c in localPath)
        {
            _ = c switch
            {
                '[' => escaped.Append("[[]"),
                '*' => escaped.Append("[*]"),
                '?' => escaped.Append("[?]"),
                _ => escaped.Append(c),
            };
        }

        return escaped.ToString();
    }

    /// <summary>
    /// True for a local path the CLI would brace-expand: a <c>{…}</c> holding a comma or <c>..</c>
    /// (<c>{a,b}</c>, <c>{1..2}</c>). No escape stops it (Appendix A #19), and the expansion can match
    /// a different file, which then gets uploaded under its own name — so such a file is refused
    /// rather than sent. Braces without a comma or range, like <c>{draft}</c>, are literal and fine.
    /// </summary>
    internal static bool HasBraceExpansion(string localPath)
    {
        var open = -1;
        for (var i = 0; i < localPath.Length; i++)
        {
            if (localPath[i] == '{')
            {
                open = i;
            }
            else if (localPath[i] == '}' && open >= 0)
            {
                var inside = localPath.AsSpan(open + 1, i - open - 1);
                if (inside.Contains(',') || inside.Contains("..", StringComparison.Ordinal))
                {
                    return true;
                }

                open = -1;
            }
        }

        return false;
    }

    private static DriveException BraceExpansionError(string localPath)
    {
        var name = Path.GetFileName(localPath);
        return new DriveException("filesystem upload", 0, string.Empty, string.Empty,
            $"The Proton Drive CLI reads '{name}' as a pattern ({{a,b}} or {{1..2}}) and would upload other files instead, so it was not uploaded.",
            DriveErrorKind.InvalidArgument)
        {
            Detail = LocalizedText.Of(StringKeys.Error.CliBraceExpansion, name),
        };
    }

    /// <summary>
    /// `filesystem download` writes a node whose name has <c>* ? : &lt; &gt; | " \</c> under a local name with
    /// each of them replaced by <c>_</c> (Appendix A #19), though Linux allows them all. Every caller
    /// expects the file under its real name, so it is moved back. Skipped when the real name is
    /// already taken locally, and on Windows, where those characters really are not allowed.
    /// </summary>
    private static void RestoreDownloadedName(string remotePath, string localFolder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var name = NodeNameOf(remotePath);
        var written = NameAsDownloaded(name);
        if (written == name)
        {
            return;
        }

        var from = Path.Combine(localFolder, written);
        var to = Path.Combine(localFolder, name);
        if (File.Exists(from) && !File.Exists(to) && !Directory.Exists(to))
        {
            File.Move(from, to);
        }
        else if (Directory.Exists(from) && !Directory.Exists(to) && !File.Exists(to))
        {
            Directory.Move(from, to);
        }
    }

    /// <summary>The local name `filesystem download` gives a node (Appendix A #19).</summary>
    internal static string NameAsDownloaded(string nodeName)
    {
        var chars = nodeName.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is '*' or '?' or ':' or '<' or '>' or '|' or '"' or '\\')
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// Runs one multi-path transfer and turns its outcome into one result per input, per
    /// docs/archive/PLAN-LOCAL-SYNC.md Appendix A #18:
    /// <list type="bullet">
    /// <item>exit 0: every input succeeded (a skip of identical content included, which `--json`
    /// only counts);</item>
    /// <item>exit 1 with `failures[]` in the `--json` summary: those files failed, by name, and the
    /// rest went through;</item>
    /// <item>exit 1 with no named failure: the CLI stopped before transferring anything because one
    /// path didn't resolve. Each input is then retried on its own call, so one bad path doesn't
    /// sink the others.</item>
    /// </list>
    /// A failure that would hit every file (signed out, offline, …) is rethrown either way.
    /// </summary>
    private async Task<IReadOnlyList<FileTransferResult>> RunBatchAsync(
        IReadOnlyList<string> arguments,
        IReadOnlyList<string> inputs,
        Func<string, string> nameOf,
        Func<string, Task> transferOne,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, string Error)> failures;
        try
        {
            await _executor.ExecuteAsync(arguments, cancellationToken);
            failures = [];
        }
        catch (DriveException ex) when (TryReadTransferFailures(ex.Stdout, out var named) && named.Count > 0)
        {
            failures = named;
        }
        catch (DriveException ex) when (DriveBatch.IsPerFileFailure(ex.Kind))
        {
            return inputs.Count == 1
                ? [new FileTransferResult(inputs[0], ex.Message)]
                : await DriveBatch.PerFileAsync(inputs, transferOne, cancellationToken);
        }

        var results = new List<FileTransferResult>(inputs.Count);
        var matched = 0;
        foreach (var input in inputs)
        {
            var name = nameOf(input);
            var failure = failures.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            if (failure.Name is not null)
            {
                matched++;
            }

            results.Add(new FileTransferResult(input, failure.Error));
        }

        // A failure whose name matches no input can't be pinned on one, and reporting the batch as
        // all-but-that succeeded would be a guess. Retrying each on its own call gives the real answer.
        return matched < failures.Count
            ? await DriveBatch.PerFileAsync(inputs, transferOne, cancellationToken)
            : results;
    }

    /// <summary>
    /// Reads `failures[]` from a transfer's `--json` summary (Appendix A #18). The summary is the
    /// first line of stdout that is a JSON object; a CLI crash can print its dump after it.
    /// </summary>
    private static bool TryReadTransferFailures(string stdout, out IReadOnlyList<(string Name, string Error)> failures)
    {
        failures = [];
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (!document.RootElement.TryGetProperty("failures", out var array) || array.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                var list = new List<(string Name, string Error)>();
                foreach (var entry in array.EnumerateArray())
                {
                    var name = ReadPlainString(entry, "name");
                    if (name is not null)
                    {
                        list.Add((name, ReadPlainString(entry, "error") ?? "Transfer failed."));
                    }
                }

                failures = list;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>The node name a remote path ends in, with the CLI's `\/` escape undone (see <see cref="CombinePath"/>).</summary>
    private static string NodeNameOf(string path)
    {
        for (var i = path.Length - 1; i >= 0; i--)
        {
            if (path[i] == '/' && (i == 0 || path[i - 1] != '\\'))
            {
                return path[(i + 1)..].Replace("\\/", "/", StringComparison.Ordinal);
            }
        }

        return path.Replace("\\/", "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// A listing response can fail to parse in two structurally different ways, and conflating
    /// them is what used to make an empty (but validly parsed) folder fall through to the
    /// text-heuristic parser and come out looking non-empty. See docs/PLAN-TECH-DEBT.md B2.1.
    /// </summary>
    private enum ListingParseOutcome
    {
        /// <summary>Valid JSON in a recognized shape. <c>items</c> is authoritative, even when empty.</summary>
        Parsed,

        /// <summary>The output isn't JSON at all (e.g. the CLI ignored --json). Fall back to the text parser.</summary>
        NotJson,

        /// <summary>Valid JSON, but not a shape we know how to read. Never guess: treat as an error.</summary>
        Malformed
    }

    private IReadOnlyList<DriveItem> ParseListing(string output, string parentPath)
    {
        var outcome = TryParseJsonListing(output, parentPath, out var items);
        switch (outcome)
        {
            case ListingParseOutcome.Parsed:
                return items;

            case ListingParseOutcome.NotJson when !_strictListingParsing:
                ListingParseWarning?.Invoke(this, $"CLI output for '{parentPath}' was not JSON; using best-effort text parsing. First line: {FirstLine(output)}");
                return ParseTextListing(output, parentPath);

            case ListingParseOutcome.NotJson:
                throw new LocalizedInvalidOperationException(
                    $"JSON output was expected for '{parentPath}' but non-JSON text arrived. First line: {FirstLine(output)}",
                    LocalizedText.Of(StringKeys.Error.CliExpectedJson, parentPath, FirstLine(output)));

            default:
                throw new LocalizedInvalidOperationException(
                    $"The Proton Drive CLI listing for '{parentPath}' could not be read: unrecognised JSON shape.",
                    LocalizedText.Of(StringKeys.Error.CliUnrecognizedJson, parentPath));
        }
    }

    private static ListingParseOutcome TryParseJsonListing(string output, string parentPath, out IReadOnlyList<DriveItem> items)
    {
        items = Array.Empty<DriveItem>();

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            return ListingParseOutcome.NotJson;
        }

        using (document)
        {
            var root = document.RootElement;

            JsonElement? entriesArray = root.ValueKind switch
            {
                JsonValueKind.Array => root,
                JsonValueKind.Object when TryGetArray(root, "items", out var array) => array,
                JsonValueKind.Object when TryGetArray(root, "entries", out var array) => array,
                JsonValueKind.Object when TryGetArray(root, "children", out var array) => array,
                _ => null
            };

            if (entriesArray is null)
            {
                return ListingParseOutcome.Malformed;
            }

            var parsed = new List<DriveItem>();
            foreach (var entry in entriesArray.Value.EnumerateArray())
            {
                if (TryParseJsonEntry(entry, parentPath, out var item))
                {
                    parsed.Add(item);
                }
            }

            items = parsed;
            return ListingParseOutcome.Parsed;
        }
    }

    private static string FirstLine(string text)
    {
        var newlineIndex = text.IndexOfAny(['\r', '\n']);
        var firstLine = newlineIndex < 0 ? text : text[..newlineIndex];
        return firstLine.Length > 200 ? firstLine[..200] + "…" : firstLine;
    }

    private static bool TryGetArray(JsonElement element, string propertyName, out JsonElement array)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Array)
        {
            array = property;
            return true;
        }

        array = default;
        return false;
    }

    /// <summary>
    /// Reads one entry using the real shape verified against cli-drive@0.4.2 in
    /// docs/archive/PLAN-LOCAL-SYNC.md Appendix A. Fields are read by their confirmed real names, not
    /// guessed aliases (see B2.4 in docs/PLAN-TECH-DEBT.md) — an entry whose shape doesn't
    /// match is skipped rather than silently fabricated, since a wrong guess here is exactly
    /// the class of bug that made an empty folder look non-empty before B2.1.
    /// </summary>
    private static bool TryParseJsonEntry(JsonElement entry, string parentPath, out DriveItem item)
    {
        var nodeId = ReadPlainString(entry, "uid");
        // The CLI's own docs say a name can fail to decrypt or collide; it falls back to the
        // node UID as the addressable name in that case (`--help`: "node UIDs can be used
        // instead"). Silently dropping such an entry would make it invisible to sync, which is
        // the same "phantom delete" failure mode B2.1 fixed for the whole-listing case.
        var name = ReadOkString(entry, "name") ?? nodeId ?? string.Empty;
        var path = CombinePath(parentPath, name);
        var type = ReadPlainString(entry, "type") ?? string.Empty;
        var isFolder = string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase);
        var owner = ReadNestedPlainString(entry, "ownedBy", "email");
        var isShared = ReadPlainBool(entry, "isShared");

        long? size = null;
        DateTimeOffset? modifiedAt = null;
        string? contentHash = null;

        if (TryGetOkObject(entry, "activeRevision", out var revision))
        {
            size = ReadPlainLong(revision, "claimedSize");
            modifiedAt = ReadPlainDateTimeOffset(revision, "claimedModificationTime");
            contentHash = ReadNestedPlainString(revision, "claimedDigests", "sha1");
        }

        // Folders have no activeRevision; their claimed mtime (when present at all) lives at
        // `folder.claimedModificationTime`. Fall back further to the server-side
        // `modificationTime`, which is good enough for folders since they aren't diffed by
        // content the way files are.
        modifiedAt ??= ReadPlainDateTimeOffset(entry, "folder", "claimedModificationTime")
            ?? ReadPlainDateTimeOffset(entry, "modificationTime");

        // A Proton Doc or Sheet is listed as an ordinary `file` whose activeRevision carries no
        // claimedSize, claimedModificationTime or sha1, and `filesystem download` skips it while
        // still exiting 0 (docs/archive/PLAN-LOCAL-SYNC.md Appendix A #17). Unflagged, a sync pair planned a
        // download for it on every run and failed when no file appeared. The media type is the one
        // signal that names it; only `application/vnd.proton.sheet` has been observed, and the
        // CLI's help names Docs too, hence the prefix.
        var isRemoteOnlyDocument = !isFolder
            && ReadPlainString(entry, "mediaType") is { } mediaType
            && mediaType.StartsWith("application/vnd.proton.", StringComparison.OrdinalIgnoreCase);

        item = new DriveItem(
            Path: path,
            Name: name,
            IsFolder: isFolder,
            Size: size,
            ModifiedAt: modifiedAt,
            Owner: owner,
            IsShared: isShared,
            NodeId: nodeId,
            ContentHash: contentHash,
            IsRemoteOnlyDocument: isRemoteOnlyDocument);

        return !string.IsNullOrWhiteSpace(item.Name);
    }

    /// <summary>Unwraps the CLI's `{ ok, value }` unwrap pattern used for decryptable string fields.</summary>
    private static string? ReadOkString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Object
            && property.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && property.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    /// <summary>
    /// Reads an object field that the CLI may or may not wrap in its `{ ok, value }` envelope
    /// (`activeRevision`) — Appendix A #1a. Both shapes are attested from real accounts: the
    /// wrapped one in Appendix A #1's original capture, the bare one in every listing taken since.
    ///
    /// Accepting only the wrapped form was a silent, expensive failure rather than an error.
    /// `claimedSize`, `claimedModificationTime` and `claimedDigests.sha1` all live inside this
    /// object, so a bare revision produced a <see cref="DriveItem"/> with no size, no hash and an
    /// mtime fallen back to the server's `modificationTime` — and the sync engine compares size
    /// first, so every already-uploaded file measured as changed and was uploaded again, on every
    /// run, forever.
    ///
    /// An `ok: false` envelope still means "undecryptable", which is genuinely no value: only a
    /// missing envelope is treated as a bare object.
    /// </summary>
    private static bool TryGetOkObject(JsonElement element, string propertyName, out JsonElement value)
    {
        value = default;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (property.TryGetProperty("ok", out var ok))
        {
            return ok.ValueKind == JsonValueKind.True
                && property.TryGetProperty("value", out value)
                && value.ValueKind == JsonValueKind.Object;
        }

        value = property;
        return true;
    }

    private static string? ReadPlainString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    /// <summary>Reads a plain (non-`{ok,value}`-wrapped) nested string, e.g. `ownedBy.email`.</summary>
    private static string? ReadNestedPlainString(JsonElement element, string propertyName, string nestedPropertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Object
            ? ReadPlainString(property, nestedPropertyName)
            : null;

    private static long? ReadPlainLong(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.TryGetInt64(out var value)
            ? value
            : null;

    private static bool ReadPlainBool(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            && property.GetBoolean();

    private static DateTimeOffset? ReadPlainDateTimeOffset(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(property.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTimeOffset? ReadPlainDateTimeOffset(JsonElement element, string propertyName, string nestedPropertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Object
            ? ReadPlainDateTimeOffset(property, nestedPropertyName)
            : null;

    private static IReadOnlyList<DriveItem> ParseTextListing(string output, string parentPath)
    {
        var items = new List<DriveItem>();
        using var reader = new StringReader(output);

        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var trimmed = line.Trim();
            var isFolder = trimmed.Contains("🗂", StringComparison.Ordinal);
            var name = trimmed[(trimmed.LastIndexOf(' ') + 1)..];
            var path = CombinePath(parentPath, name);

            items.Add(new DriveItem(path, name, isFolder));
        }

        return items;
    }

    /// <summary>
    /// Builds a remote path, escaping any <c>/</c> inside the node's own name as <c>\/</c> — the
    /// convention `filesystem list --help` documents ("Escape / in node names with a backslash",
    /// example `/my-files/folder/foo\/bar`).
    ///
    /// Without this, a node genuinely named <c>foo/bar</c> produced a path indistinguishable from a
    /// folder <c>foo</c> containing <c>bar</c>, so every command aimed at it — download, rename,
    /// trash — failed with "Node not found". Not hypothetical, just unobserved: Proton allows the
    /// character, only the path syntax needs the escape.
    /// </summary>
    public static string CombinePath(string parentPath, string name)
    {
        var escapedName = EscapeNodeName(name);
        if (string.IsNullOrWhiteSpace(parentPath) || parentPath == "/")
        {
            return "/" + escapedName;
        }

        return parentPath.TrimEnd('/') + "/" + escapedName;
    }

    /// <summary>
    /// True when a node's name contains a character that makes it unrepresentable as a local file.
    /// On Linux <c>/</c> is the one byte a filename may not contain, so such a node cannot be
    /// mirrored under its real name at all — which is why the sync engine skips them rather than
    /// inventing a substitute (see <see cref="Sync.RemoteScanner"/>).
    /// </summary>
    public static bool HasUnmappableName(string name) => name.Contains('/', StringComparison.Ordinal);

    /// <summary>
    /// Escapes the path-separator meaning out of a node's own name.
    /// </summary>
    /// <remarks>
    /// Only <c>/</c> is escaped, because that is the only escape the CLI documents. A name containing
    /// the literal two characters <c>\/</c> would therefore round-trip ambiguously — unresolvable
    /// without knowing the CLI's exact unescaping, and not worth guessing at for a case Proton's own
    /// clients would struggle to create.
    /// </remarks>
    private static string EscapeNodeName(string name)
        => name.Contains('/', StringComparison.Ordinal) ? name.Replace("/", "\\/", StringComparison.Ordinal) : name;
}
