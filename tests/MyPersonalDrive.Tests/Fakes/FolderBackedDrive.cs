using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Tests.Fakes;

/// <summary>
/// A cloud drive that is really a temp folder: files are stored on disk, listed with real sizes and
/// modified times, and hashed with the same <see cref="ContentHashers"/> the app uses, so a relay
/// between two of these checks hashes exactly as it would between two real providers. The batch
/// methods use the interface's per-file defaults, and each batch call is counted, as is how many
/// were running at once.
/// </summary>
public sealed class FolderBackedDrive : ICloudDriveProvider, IDriveOperations, IDisposable
{
    private readonly HashSet<string> _remoteOnlyNames = new(StringComparer.Ordinal);

    private int _callsInFlight;

    /// <param name="batchesTransfers">Declares <see cref="ProviderCapabilities.BatchesTransfers"/>, as Proton does.</param>
    public FolderBackedDrive(ProviderId id, RemoteHashAlgorithm hash, IProviderPathSyntax paths, int maxConcurrency = 4, bool batchesTransfers = false)
    {
        Id = id;
        Paths = paths;
        Capabilities = new ProviderCapabilities(
            RemoteHash: hash, SupportsServerSideMove: true, SupportsServerSideCopy: true, CopyIsAsynchronous: false,
            SupportsBatchMove: false, SupportsDelta: false, RequiresRemoteViewInvalidation: false,
            MaxSingleShotUploadBytes: null, UploadChunkSizeBytes: null, MaxRecommendedConcurrency: maxConcurrency,
            UploadKeepsModificationTime: true, SupportsShareLinks: false, BatchesTransfers: batchesTransfers);
    }

    public string Root { get; } = Directory.CreateTempSubdirectory("MyPersonalDrive.Tests.FolderBackedDrive").FullName;

    public int DownloadBatchCalls;
    public int UploadBatchCalls;

    /// <summary>The most batch calls (download or upload) this drive had running at once.</summary>
    public int MaxCallsInFlight;

    /// <summary>How long each batch call takes, so calls that run side by side overlap visibly.</summary>
    public TimeSpan CallDelay { get; set; }

    /// <summary>A file name whose upload fails with this message, as a per-file permission error.</summary>
    public Func<string, string?> FailUploadOf { get; set; } = _ => null;

    /// <summary>A file name whose upload fails with this kind, as a quota or network failure would.</summary>
    public Func<string, DriveErrorKind?> FailUploadWith { get; set; } = _ => null;

    /// <summary>Names whose download writes different bytes than the stored file, as a corrupted transfer would.</summary>
    public HashSet<string> CorruptDownloads { get; } = new(StringComparer.Ordinal);

    /// <summary>Makes every call fail as if the account were signed out.</summary>
    public bool SignedOut { get; set; }

    public ProviderId Id { get; }
    public string DisplayName => Id.ToString();
    public ProviderCapabilities Capabilities { get; }
    public IDriveOperations Operations => this;
    public IDriveAuthenticator Auth => throw new NotSupportedException();
    public IProviderPathSyntax Paths { get; }
    public IRemoteViewInvalidator? RemoteView => null;
    public IProviderDiagnostics? Diagnostics => null;
    public IDeltaSource? DeltaSource => null;
    public IStorageUsageSource? StorageUsage => null;
    public IThumbnailSource? Thumbnails => null;
#pragma warning disable CS0067 // Required by ICloudDriveProvider; nothing here raises them.
    public event EventHandler<ProviderActivity>? Activity;
    public event EventHandler<string>? ListingParseWarning;
#pragma warning restore CS0067

    /// <summary>Stores a file at <paramref name="remotePath"/>, optionally with a given modified time.</summary>
    public void Put(string remotePath, string content, DateTime? modifiedUtc = null)
    {
        var local = LocalPathOf(remotePath);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        if (modifiedUtc is { } time)
        {
            File.SetLastWriteTimeUtc(local, time);
        }
    }

    /// <summary>Lists this file as a Docs/Sheets-style document with no bytes to download.</summary>
    public void PutRemoteOnlyDocument(string remotePath)
    {
        Put(remotePath, string.Empty);
        _remoteOnlyNames.Add(Path.GetFileName(remotePath));
    }

    public string LocalPathOf(string remotePath)
        => Path.Combine(Root, remotePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    public async Task<IReadOnlyList<DriveItem>> ListFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfSignedOut();
        var folder = LocalPathOf(path);
        var hasher = ContentHashers.For(Capabilities.RemoteHash);
        var items = new List<DriveItem>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            var remotePath = Paths.Combine(path, name);
            if (Directory.Exists(entry))
            {
                items.Add(new DriveItem(remotePath, name, IsFolder: true));
                continue;
            }

            var remoteOnly = _remoteOnlyNames.Contains(name);
            var info = new FileInfo(entry);
            items.Add(new DriveItem(
                remotePath, name, IsFolder: false,
                Size: remoteOnly ? null : info.Length,
                ModifiedAt: new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                NodeId: remotePath,
                ContentHash: remoteOnly || hasher is null ? null : await hasher.ComputeAsync(entry, cancellationToken),
                IsRemoteOnlyDocument: remoteOnly));
        }

        return items;
    }

    public Task DownloadFileAsync(string path, string localFolder, CancellationToken cancellationToken = default)
    {
        ThrowIfSignedOut();
        var source = LocalPathOf(path);
        if (!File.Exists(source))
        {
            throw new DriveException($"download {path}", 1, string.Empty, string.Empty, $"Node not found: {path}", DriveErrorKind.NotFound);
        }

        var name = Path.GetFileName(source);
        var target = Path.Combine(localFolder, name);
        if (CorruptDownloads.Contains(name))
        {
            File.WriteAllText(target, "corrupted in transit");
        }
        else
        {
            File.Copy(source, target, overwrite: true);
        }

        return Task.CompletedTask;
    }

    public Task UploadFilesAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
    {
        ThrowIfSignedOut();
        foreach (var localPath in localPaths)
        {
            var name = Path.GetFileName(localPath);
            if (FailUploadOf(name) is { } error)
            {
                throw new DriveException($"upload {name}", 1, string.Empty, string.Empty, error, DriveErrorKind.PermissionDenied);
            }

            if (FailUploadWith(name) is { } kind)
            {
                throw new DriveException($"upload {name}", 1, string.Empty, string.Empty, $"{kind} on {name}", kind);
            }

            var target = LocalPathOf(Paths.Combine(parentPath, name));
            if (File.Exists(target))
            {
                switch (strategy)
                {
                    case UploadConflictStrategy.Skip:
                        continue;
                    case UploadConflictStrategy.None:
                        throw new DriveException($"upload {name}", 409, string.Empty, string.Empty, $"{name} already exists", DriveErrorKind.AlreadyExists);
                    case UploadConflictStrategy.KeepBoth:
                        target = Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(name)} (1){Path.GetExtension(name)}");
                        break;
                }
            }

            File.Copy(localPath, target, overwrite: true);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(localPath));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileTransferResult>> UploadBatchAsync(IReadOnlyList<string> localPaths, string parentPath, UploadConflictStrategy strategy = UploadConflictStrategy.None, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref UploadBatchCalls);
        return TrackCallAsync(() => DriveBatch.PerFileAsync(localPaths, path => UploadFilesAsync([path], parentPath, strategy, cancellationToken), cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<FileTransferResult>> DownloadBatchAsync(IReadOnlyList<string> paths, string localFolder, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref DownloadBatchCalls);
        return TrackCallAsync(() => DriveBatch.PerFileAsync(paths, path => DownloadFileAsync(path, localFolder, cancellationToken), cancellationToken), cancellationToken);
    }

    private async Task<T> TrackCallAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        var inFlight = Interlocked.Increment(ref _callsInFlight);
        try
        {
            int max;
            while (inFlight > (max = Volatile.Read(ref MaxCallsInFlight)) && Interlocked.CompareExchange(ref MaxCallsInFlight, inFlight, max) != max)
            {
            }

            if (CallDelay > TimeSpan.Zero)
            {
                await Task.Delay(CallDelay, cancellationToken);
            }

            return await call();
        }
        finally
        {
            Interlocked.Decrement(ref _callsInFlight);
        }
    }

    public Task CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(LocalPathOf(Paths.Combine(parentPath, name)));
        return Task.CompletedTask;
    }

    /// <summary>Remote paths moved to the trash, in order.</summary>
    public List<string> Trashed { get; } = [];

    /// <summary>Moves the item into a folder beside the drive, so it leaves every listing as a real trash would.</summary>
    public Task TrashItemAsync(string path, CancellationToken cancellationToken = default)
    {
        ThrowIfSignedOut();
        var local = LocalPathOf(path);
        var target = Path.Combine(Root + "-trash", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root + "-trash");
        if (Directory.Exists(local))
        {
            Directory.Move(local, target);
        }
        else if (File.Exists(local))
        {
            File.Move(local, target);
        }
        else
        {
            throw new DriveException($"trash {path}", 1, string.Empty, string.Empty, $"Node not found: {path}", DriveErrorKind.NotFound);
        }

        Trashed.Add(path);
        return Task.CompletedTask;
    }
    public Task RenameItemAsync(string path, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task MoveItemsAsync(IReadOnlyList<string> paths, string targetParentPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task CopyItemAsync(string sourcePath, string targetParentPath, string? newName = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<string> CreateShareLinkAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public void Dispose()
    {
        foreach (var folder in new[] { Root, Root + "-trash" })
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private void ThrowIfSignedOut()
    {
        if (SignedOut)
        {
            throw new DriveException("any", 1, string.Empty, string.Empty, "Please login first.", DriveErrorKind.NotAuthenticated);
        }
    }
}
