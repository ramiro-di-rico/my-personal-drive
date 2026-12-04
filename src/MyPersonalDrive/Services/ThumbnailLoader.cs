using MyPersonalDrive.Models;
using MyPersonalDrive.Services.Providers;

namespace MyPersonalDrive.Services;

/// <summary>
/// Fetches gallery thumbnails through a provider's <see cref="IThumbnailSource"/>, a few at a time,
/// and remembers the last <see cref="DefaultCapacity"/> of them in memory — the listing rebuilds
/// every row on each refresh or filter change, and this is what makes that free
/// (docs/archive/PLAN-THUMBNAILS.md §2). Nothing is written to disk.
///
/// A thumbnail is decoration, so every failure except cancellation reads as "no thumbnail": the
/// tile keeps its glyph and nothing reaches the status bar.
/// </summary>
public sealed class ThumbnailLoader
{
    public const int DefaultCapacity = 256;

    private readonly IThumbnailSource _source;
    private readonly SemaphoreSlim _gate;
    private readonly int _capacity;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[]? Bytes)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, byte[]? Bytes)> _recency = new();

    public ThumbnailLoader(IThumbnailSource source, int maxConcurrency, int capacity = DefaultCapacity)
    {
        _source = source;
        _gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>
    /// Whether asking is worth a request: a file with real content, in a format the app decodes.
    /// Both backends also thumbnail videos and documents; that is out of scope (§4).
    /// </summary>
    public static bool CanHaveThumbnail(DriveItem item)
        => !item.IsFolder && !item.IsRemoteOnlyDocument && ImagePreviewPolicy.IsSupportedImageName(item.Name);

    /// <returns>The encoded thumbnail, or null when there is none or it could not be fetched.</returns>
    /// <exception cref="OperationCanceledException">The tile went away before the thumbnail arrived.</exception>
    public async Task<byte[]?> LoadAsync(DriveItem item, CancellationToken cancellationToken = default)
    {
        var key = KeyFor(item);
        if (TryGetCached(key, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Another tile for the same item may have fetched it while this one queued.
            if (TryGetCached(key, out cached))
            {
                return cached;
            }

            var bytes = await _source.GetThumbnailAsync(item, cancellationToken);
            if (bytes is { Length: 0 })
            {
                bytes = null;
            }

            // "No thumbnail" is cached as well: the backend answered, and asking again on every
            // scroll past the tile would get the same answer.
            Store(key, bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is DriveException or HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            // Not cached: throttling or a dropped connection may well succeed next time.
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The modified time and size are in the key so an edited image is fetched again.</summary>
    private static string KeyFor(DriveItem item)
        => $"{item.NodeId ?? item.Path}|{item.ModifiedAt?.UtcTicks}|{item.Size}";

    private bool TryGetCached(string key, out byte[]? bytes)
    {
        lock (_cacheLock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _recency.Remove(node);
                _recency.AddFirst(node);
                bytes = node.Value.Bytes;
                return true;
            }
        }

        bytes = null;
        return false;
    }

    private void Store(string key, byte[]? bytes)
    {
        lock (_cacheLock)
        {
            if (_entries.Remove(key, out var existing))
            {
                _recency.Remove(existing);
            }

            _entries[key] = _recency.AddFirst((key, bytes));
            while (_entries.Count > _capacity && _recency.Last is { } oldest)
            {
                _recency.RemoveLast();
                _entries.Remove(oldest.Value.Key);
            }
        }
    }
}
