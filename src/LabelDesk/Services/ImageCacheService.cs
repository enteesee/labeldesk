using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LabelDesk.Services;

/// <summary>
/// Thread-safe, memory-bounded LRU cache for downscaled display images with
/// in-flight deduplication and cancellable background Next/Prev prefetching.
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    public const long DefaultMaxCacheBytes = 192L * 1024 * 1024; // 192 MB
    public const int DefaultMaxCacheItems = 7;

    private sealed class CacheNodeValue
    {
        public required string Path { get; init; }
        public required LoadedDisplayImage Image { get; init; }
    }

    private sealed class InFlightEntry
    {
        public Task<LoadedDisplayImage> Task { get; }
        public CancellationTokenSource InternalCts { get; }
        public bool IsForeground;
        public int ActiveWaiters;

        public InFlightEntry(Task<LoadedDisplayImage> task, CancellationTokenSource cts, bool isForeground)
        {
            Task = task;
            InternalCts = cts;
            IsForeground = isForeground;
        }
    }

    private readonly object _lock = new();
    private readonly long _maxCacheBytes;
    private readonly int _maxCacheItems;
    private readonly Dictionary<string, LinkedListNode<CacheNodeValue>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheNodeValue> _lru = new();
    private readonly Dictionary<string, InFlightEntry> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    private long _currentBytes;
    private string? _protectedPath;
    private CancellationTokenSource? _prefetchCts;
    private bool _disposed;

    public ImageCacheService(
        long maxCacheBytes = DefaultMaxCacheBytes,
        int maxCacheItems = DefaultMaxCacheItems)
    {
        _maxCacheBytes = Math.Max(32L * 1024 * 1024, maxCacheBytes);
        _maxCacheItems = Math.Max(2, maxCacheItems);
    }

    public int CachedCount
    {
        get { lock (_lock) return _map.Count; }
    }

    public long CachedBytes
    {
        get { lock (_lock) return _currentBytes; }
    }

    /// <summary>
    /// Fast synchronous lookup for instant, flicker-free Next/Prev switching on cache hits.
    /// Automatically invalidates if the file on disk changed size or modification timestamp.
    /// </summary>
    public bool TryGet(string filePath, out LoadedDisplayImage? image)
    {
        image = null;
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        CacheNodeValue? candidate;
        lock (_lock)
        {
            if (_disposed || !_map.TryGetValue(filePath, out var node))
                return false;
            candidate = node.Value;
        }

        if (!IsFileMetadataStillValid(candidate.Image))
        {
            RemoveEntry(filePath);
            return false;
        }

        lock (_lock)
        {
            if (_disposed || !_map.TryGetValue(filePath, out var node))
                return false;

            _lru.Remove(node);
            _lru.AddFirst(node);
            _protectedPath = filePath;
            image = node.Value.Image;
            return true;
        }
    }

    /// <summary>
    /// Loads a display image asynchronously on a ThreadPool worker, reusing cache or joining an
    /// already running prefetch task for the same path when possible.
    /// </summary>
    public async Task<LoadedDisplayImage> GetOrLoadAsync(
        string filePath,
        bool forceReload = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Đường dẫn ảnh trống.", nameof(filePath));

        cancellationToken.ThrowIfCancellationRequested();

        // Cancel background prefetch for OTHER images so CPU is dedicated to the foreground image,
        // while keeping any in-flight prefetch of THIS exact target path alive so we can join it.
        CancelPrefetchExcept(forceReload ? null : filePath);

        if (!forceReload && TryGet(filePath, out var cached) && cached != null)
            return cached;

        if (forceReload)
            RemoveEntry(filePath);

        InFlightEntry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _protectedPath = filePath;

            if (!forceReload &&
                _inFlight.TryGetValue(filePath, out var existing) &&
                !existing.InternalCts.IsCancellationRequested)
            {
                existing.IsForeground = true;
                existing.ActiveWaiters++;
                entry = existing;
            }
            else
            {
                entry = StartDecodeLocked(filePath, isForeground: true);
                entry.ActiveWaiters++;
            }
        }

        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                entry.ActiveWaiters--;
                if (entry.ActiveWaiters <= 0 && !entry.Task.IsCompleted && entry.IsForeground)
                {
                    // Caller cancelled and no other waiter needs this foreground load -> abort wasted decode
                    try { entry.InternalCts.Cancel(); } catch { /* ignore */ }
                }
            }
        }
    }

    /// <summary>
    /// Prefetches neighboring images (e.g. Next, Prev) sequentially in the background while
    /// respecting the cache memory limit and avoiding work for already-cached files.
    /// </summary>
    public void PrefetchInBackground(string currentPath, IReadOnlyList<string> neighborPaths)
    {
        if (neighborPaths == null || neighborPaths.Count == 0)
            return;

        CancellationToken loopCt;
        lock (_lock)
        {
            if (_disposed) return;
            _protectedPath = currentPath;

            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchCts = new CancellationTokenSource();
            loopCt = _prefetchCts.Token;
        }

        var targets = neighborPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && !string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targets.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            foreach (string path in targets)
            {
                if (loopCt.IsCancellationRequested)
                    break;

                if (IsAlreadyCachedAndValid(path))
                    continue;

                InFlightEntry? entry = null;
                lock (_lock)
                {
                    if (_disposed || loopCt.IsCancellationRequested)
                        break;

                    if (_map.ContainsKey(path))
                        continue;

                    if (_inFlight.TryGetValue(path, out var existing) && !existing.InternalCts.IsCancellationRequested)
                    {
                        entry = existing;
                    }
                    else
                    {
                        entry = StartDecodeLocked(path, isForeground: false);
                    }
                }

                if (entry == null)
                    continue;

                try
                {
                    await entry.Task.WaitAsync(loopCt).ConfigureAwait(false);
                }
                catch
                {
                    // Background prefetch must never crash or throw unobserved exceptions;
                    // errors on corrupted files are surfaced cleanly if/when user navigates to them.
                }
            }
        });
    }

    public void CancelPrefetch()
    {
        CancelPrefetchExcept(null);
    }

    public void CancelPrefetchExcept(string? keepPath)
    {
        lock (_lock)
        {
            if (_prefetchCts != null)
            {
                try { _prefetchCts.Cancel(); } catch { /* ignore */ }
                _prefetchCts.Dispose();
                _prefetchCts = null;
            }

            foreach (var kv in _inFlight)
            {
                if (!kv.Value.IsForeground &&
                    (keepPath == null || !string.Equals(kv.Key, keepPath, StringComparison.OrdinalIgnoreCase)))
                {
                    try { kv.Value.InternalCts.Cancel(); } catch { /* ignore */ }
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            CancelPrefetchLocked();
            foreach (var kv in _inFlight)
            {
                try { kv.Value.InternalCts.Cancel(); } catch { /* ignore */ }
            }
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
            _protectedPath = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelPrefetchLocked();
            foreach (var kv in _inFlight)
            {
                try { kv.Value.InternalCts.Cancel(); } catch { /* ignore */ }
            }
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
            _protectedPath = null;
        }
    }

    // =========================================================================
    // INTERNAL HELPERS
    // =========================================================================

    private InFlightEntry StartDecodeLocked(string filePath, bool isForeground)
    {
        var internalCts = new CancellationTokenSource();
        CancellationToken ct = internalCts.Token;

        Task<LoadedDisplayImage> task = Task.Run(() =>
        {
            var loaded = ImageProcessingService.LoadDisplayImage(filePath, ct);
            StoreInCache(loaded, promoteToFront: isForeground);
            return loaded;
        }, ct);

        var entry = new InFlightEntry(task, internalCts, isForeground);
        _inFlight[filePath] = entry;

        _ = task.ContinueWith(_ =>
        {
            lock (_lock)
            {
                if (_inFlight.TryGetValue(filePath, out var current) && ReferenceEquals(current, entry))
                    _inFlight.Remove(filePath);
                internalCts.Dispose();
            }
        }, TaskScheduler.Default);

        return entry;
    }

    private void StoreInCache(LoadedDisplayImage image, bool promoteToFront)
    {
        lock (_lock)
        {
            if (_disposed) return;

            if (_map.TryGetValue(image.FilePath, out var existing))
            {
                _currentBytes -= existing.Value.Image.EstimatedBytes;
                _lru.Remove(existing);
                _map.Remove(image.FilePath);
            }

            var node = new LinkedListNode<CacheNodeValue>(new CacheNodeValue
            {
                Path = image.FilePath,
                Image = image
            });

            if (promoteToFront || _lru.First == null)
            {
                _lru.AddFirst(node);
            }
            else
            {
                // Place prefetched neighbor right after the current foreground entry so
                // it isn't immediately evicted ahead of older visited entries.
                _lru.AddAfter(_lru.First, node);
            }

            _map[image.FilePath] = node;
            _currentBytes += image.EstimatedBytes;
            EvictIfNeededLocked();
        }
    }

    private void EvictIfNeededLocked()
    {
        while ((_currentBytes > _maxCacheBytes || _lru.Count > _maxCacheItems) && _lru.Count > 1)
        {
            var victim = _lru.Last;
            if (victim != null &&
                _protectedPath != null &&
                string.Equals(victim.Value.Path, _protectedPath, StringComparison.OrdinalIgnoreCase))
            {
                victim = victim.Previous;
            }

            if (victim == null)
                break;

            _lru.Remove(victim);
            _map.Remove(victim.Value.Path);
            _currentBytes -= victim.Value.Image.EstimatedBytes;
        }
    }

    private void RemoveEntry(string filePath)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(filePath, out var node))
            {
                _lru.Remove(node);
                _map.Remove(filePath);
                _currentBytes -= node.Value.Image.EstimatedBytes;
            }
        }
    }

    private bool IsAlreadyCachedAndValid(string filePath)
    {
        CacheNodeValue? val;
        lock (_lock)
        {
            if (!_map.TryGetValue(filePath, out var node))
                return false;
            val = node.Value;
        }

        if (IsFileMetadataStillValid(val.Image))
            return true;

        RemoveEntry(filePath);
        return false;
    }

    private static bool IsFileMetadataStillValid(LoadedDisplayImage image)
    {
        try
        {
            var fi = new FileInfo(image.FilePath);
            return fi.Exists &&
                   fi.Length == image.FileLength &&
                   fi.LastWriteTimeUtc == image.LastWriteUtc;
        }
        catch
        {
            return false;
        }
    }

    private void CancelPrefetchLocked()
    {
        if (_prefetchCts != null)
        {
            try { _prefetchCts.Cancel(); } catch { /* ignore */ }
            _prefetchCts.Dispose();
            _prefetchCts = null;
        }
    }
}
