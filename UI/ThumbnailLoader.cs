using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using PotatoVN.ScreenshotAlbum.Storage;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PotatoVN.ScreenshotAlbum.UI;

internal enum ThumbnailLoadStatus
{
    Loaded,
    Missing,
    InvalidImage
}

internal readonly record struct ThumbnailLoadResult(
    BitmapImage? Bitmap,
    ThumbnailLoadStatus Status);

internal static class ThumbnailLoader
{
    private const int MaxCacheEntries = 450;
    private const int DiskCachePruneIntervalWrites = 50;
    private const int DiskCacheMaxFiles = 1200;
    private const int DiskCacheTargetFiles = 900;
    private const long DiskCacheMaxBytes = 260L * 1024 * 1024;
    private const long DiskCacheTargetBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan UiDecodeTimeout = TimeSpan.FromSeconds(30);
    private static readonly SemaphoreSlim IoGate = new(3, 3);
    private static readonly SemaphoreSlim UiDecodeGate = new(1, 1);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> FastPathToCacheKey = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<CacheEntry> Lru = new();
    private static readonly string ThumbCacheDirectory = Path.Combine(
        AlbumStore.GetDefaultDataDirectory(),
        AlbumStore.ThumbCacheFolderName);
    private static int _diskCacheWrites;
    private static int _diskCachePruneRunning;

    public static bool TryGetCachedFast(string path, int decodePixelWidth, out BitmapImage? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(path) || decodePixelWidth <= 0)
        {
            return false;
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(path);
        }
        catch
        {
            return false;
        }

        string fastPathKey = BuildFastPathKey(normalizedPath, decodePixelWidth);
        lock (CacheLock)
        {
            if (FastPathToCacheKey.TryGetValue(fastPathKey, out string? cacheKey) &&
                Cache.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }

            FastPathToCacheKey.Remove(fastPathKey);
        }

        return false;
    }

    public static async Task<BitmapImage?> LoadAsync(string path, int decodePixelWidth, CancellationToken ct)
    {
        ThumbnailLoadResult result = await LoadWithStatusAsync(path, decodePixelWidth, ct).ConfigureAwait(false);
        return result.Bitmap;
    }

    public static async Task<ThumbnailLoadResult> LoadWithStatusAsync(
        string path,
        int decodePixelWidth,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ThumbnailLoadResult(null, ThumbnailLoadStatus.Missing);
        }

        if (decodePixelWidth > 0 && TryGetCachedFast(path, decodePixelWidth, out BitmapImage? fastCached) && fastCached is not null)
        {
            return new ThumbnailLoadResult(fastCached, ThumbnailLoadStatus.Loaded);
        }

        ct.ThrowIfCancellationRequested();
        DispatcherQueue? dispatcher = DispatcherQueue.GetForCurrentThread();

        PreparedLoad loadResult;
        try
        {
            loadResult = await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                string normalizedPath;
                long fileSize;
                long lastWriteTicks;
                try
                {
                    normalizedPath = Path.GetFullPath(path);
                    var fileInfo = new FileInfo(normalizedPath);
                    if (!fileInfo.Exists)
                    {
                        return new PreparedLoad(null, null, null, false, null, ThumbnailLoadStatus.Missing);
                    }

                    fileSize = fileInfo.Length;
                    if (fileSize <= 0)
                    {
                        return new PreparedLoad(null, null, null, false, null, ThumbnailLoadStatus.InvalidImage);
                    }

                    lastWriteTicks = fileInfo.LastWriteTimeUtc.Ticks;
                }
                catch
                {
                    return new PreparedLoad(null, null, null, false, null, ThumbnailLoadStatus.Missing);
                }

                string? cacheKey = decodePixelWidth > 0
                    ? BuildCacheKey(normalizedPath, fileSize, lastWriteTicks, decodePixelWidth)
                    : null;
                string? fastPathKey = cacheKey is null
                    ? null
                    : BuildFastPathKey(normalizedPath, decodePixelWidth);
                if (cacheKey is not null && TryGetCached(cacheKey, out BitmapImage? cached) && cached is not null)
                {
                    return new PreparedLoad(cacheKey, fastPathKey, null, false, cached, ThumbnailLoadStatus.Loaded);
                }

                await IoGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (cacheKey is not null)
                    {
                        (byte[] bytes, bool isPreScaledThumb) loaded =
                            await LoadThumbnailBytesAsync(cacheKey, normalizedPath, decodePixelWidth, ct).ConfigureAwait(false);
                        return new PreparedLoad(cacheKey, fastPathKey, loaded.bytes, loaded.isPreScaledThumb, null, ThumbnailLoadStatus.Loaded);
                    }

                    byte[] bytes = await ReadAllBytesAsync(normalizedPath, ct).ConfigureAwait(false);
                    return new PreparedLoad(null, null, bytes, false, null, ThumbnailLoadStatus.Loaded);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    ThumbnailLoadStatus failStatus = File.Exists(normalizedPath)
                        ? ThumbnailLoadStatus.InvalidImage
                        : ThumbnailLoadStatus.Missing;
                    return new PreparedLoad(null, null, null, false, null, failStatus);
                }
                finally
                {
                    IoGate.Release();
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new ThumbnailLoadResult(null, ThumbnailLoadStatus.InvalidImage);
        }

        ct.ThrowIfCancellationRequested();
        if (loadResult.CachedBitmap is not null)
        {
            return new ThumbnailLoadResult(loadResult.CachedBitmap, ThumbnailLoadStatus.Loaded);
        }

        if (loadResult.Bytes is null)
        {
            ThumbnailLoadStatus status = loadResult.Status == ThumbnailLoadStatus.Loaded
                ? ThumbnailLoadStatus.InvalidImage
                : loadResult.Status;
            return new ThumbnailLoadResult(null, status);
        }

        await UiDecodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            int uiDecodeWidth = loadResult.IsPreScaledThumb ? 0 : decodePixelWidth;
            BitmapImage bitmap = await DecodeOnUiAsync(dispatcher, loadResult.Bytes, uiDecodeWidth, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (loadResult.CacheKey is not null && loadResult.FastPathKey is not null)
            {
                AddOrUpdateCache(loadResult.CacheKey, loadResult.FastPathKey, bitmap);
            }

            return new ThumbnailLoadResult(bitmap, ThumbnailLoadStatus.Loaded);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new ThumbnailLoadResult(null, ThumbnailLoadStatus.InvalidImage);
        }
        finally
        {
            UiDecodeGate.Release();
        }
    }

    public static void InvalidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(path);
        }
        catch
        {
            normalizedPath = path.Trim();
        }

        string fastPathPrefix = normalizedPath + "|";
        var diskPaths = new List<string>();
        lock (CacheLock)
        {
            List<CacheEntry>? entries = null;
            foreach (KeyValuePair<string, LinkedListNode<CacheEntry>> pair in Cache)
            {
                if (pair.Value.Value.FastPathKey.StartsWith(fastPathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    (entries ??= new List<CacheEntry>()).Add(pair.Value.Value);
                }
            }

            if (entries is null)
            {
                return;
            }

            foreach (CacheEntry entry in entries)
            {
                diskPaths.Add(GetDiskCachePath(entry.Key));
                if (Cache.Remove(entry.Key, out LinkedListNode<CacheEntry>? node))
                {
                    Lru.Remove(node);
                    if (FastPathToCacheKey.TryGetValue(entry.FastPathKey, out string? mappedKey) &&
                        string.Equals(mappedKey, entry.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        FastPathToCacheKey.Remove(entry.FastPathKey);
                    }
                }
            }
        }

        foreach (string diskPath in diskPaths)
        {
            TryDeleteFile(diskPath);
        }
    }

    public static void Clear()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            FastPathToCacheKey.Clear();
            Lru.Clear();
        }
    }

    public static void ClearDiskCache()
    {
        try
        {
            if (Directory.Exists(ThumbCacheDirectory))
            {
                Directory.Delete(ThumbCacheDirectory, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string BuildCacheKey(string normalizedPath, long fileSize, long lastWriteTicks, int decodePixelWidth) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"v2|{normalizedPath}|{fileSize}|{lastWriteTicks}|{decodePixelWidth}");

    private static string BuildFastPathKey(string normalizedPath, int decodePixelWidth) =>
        string.Concat(normalizedPath, "|", decodePixelWidth.ToString(CultureInfo.InvariantCulture));

    private static string GetDiskCachePath(string cacheKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey));
        string fileName = Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + ".jpg";
        return Path.Combine(ThumbCacheDirectory, fileName);
    }

    private static async Task<(byte[] Bytes, bool IsPreScaled)> LoadThumbnailBytesAsync(
        string cacheKey,
        string sourcePath,
        int decodePixelWidth,
        CancellationToken ct)
    {
        string cachePath = GetDiskCachePath(cacheKey);
        byte[]? cachedBytes = await TryReadCachedThumbBytesAsync(cachePath, ct).ConfigureAwait(false);
        if (cachedBytes is not null)
        {
            return (cachedBytes, true);
        }

        byte[]? generated = await TryCreateThumbnailJpegAsync(sourcePath, decodePixelWidth, ct).ConfigureAwait(false);
        if (generated is { Length: > 0 })
        {
            TryWriteCacheFileAtomic(cachePath, generated, ct);
            return (generated, true);
        }

        return (await ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false), false);
    }

    private static async Task<byte[]?> TryReadCachedThumbBytesAsync(string cachePath, CancellationToken ct)
    {
        try
        {
            var fileInfo = new FileInfo(cachePath);
            if (!fileInfo.Exists || fileInfo.Length <= 0 || fileInfo.Length > int.MaxValue)
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(
                cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                16384,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            byte[] buffer = new byte[(int)fileInfo.Length];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            if (offset <= 0)
            {
                return null;
            }

            if (offset != buffer.Length)
            {
                Array.Resize(ref buffer, offset);
            }

            return buffer;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> TryCreateThumbnailJpegAsync(
        string sourcePath,
        int decodePixelWidth,
        CancellationToken ct)
    {
        if (decodePixelWidth <= 0)
        {
            return null;
        }

        try
        {
            using var fileStream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using IRandomAccessStream sourceStream = fileStream.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(sourceStream).AsTask(ct).ConfigureAwait(false);
            uint sourceWidth = decoder.PixelWidth;
            uint sourceHeight = decoder.PixelHeight;
            if (sourceWidth == 0 || sourceHeight == 0)
            {
                return null;
            }

            uint targetWidth = sourceWidth;
            uint targetHeight = sourceHeight;
            var transform = new BitmapTransform();
            if (sourceWidth > (uint)decodePixelWidth)
            {
                targetWidth = (uint)decodePixelWidth;
                targetHeight = Math.Max(1u, (uint)Math.Round(sourceHeight * (double)targetWidth / sourceWidth));
                transform.ScaledWidth = targetWidth;
                transform.ScaledHeight = targetHeight;
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }

            PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
            byte[] pixels = pixelData.DetachPixelData();
            long expectedLength = (long)targetWidth * targetHeight * 4;
            if (pixels.LongLength < expectedLength)
            {
                return null;
            }

            using var output = new InMemoryRandomAccessStream();
            var encoderProps = new BitmapPropertySet
            {
                ["ImageQuality"] = new BitmapTypedValue(0.90f, PropertyType.Single)
            };
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
                BitmapEncoder.JpegEncoderId,
                output,
                encoderProps).AsTask(ct).ConfigureAwait(false);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                targetWidth,
                targetHeight,
                decoder.DpiX > 0 ? decoder.DpiX : 96,
                decoder.DpiY > 0 ? decoder.DpiY : 96,
                pixels);
            await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            output.Seek(0);
            uint size = checked((uint)output.Size);
            if (size == 0)
            {
                return null;
            }

            using Stream encodedStream = output.AsStreamForRead();
            using var buffer = new MemoryStream((int)size);
            await encodedStream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            return buffer.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteCacheFileAtomic(string cachePath, byte[] bytes, CancellationToken ct)
    {
        string? tempPath = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            string? directory = Path.GetDirectoryName(cachePath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.None))
            {
                stream.Write(bytes, 0, bytes.Length);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, cachePath, overwrite: true);
            tempPath = null;

            int writeCount = Interlocked.Increment(ref _diskCacheWrites);
            if (writeCount == 1 || writeCount % DiskCachePruneIntervalWrites == 0)
            {
                QueueDiskCachePrune();
            }
        }
        catch
        {
        }
        finally
        {
            if (tempPath is not null)
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var buffer = new MemoryStream(stream.Length is > 0 and <= int.MaxValue ? (int)stream.Length : 0);
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<BitmapImage> DecodeOnUiAsync(
        DispatcherQueue? dispatcher,
        byte[] bytes,
        int decodePixelWidth,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (dispatcher is null)
        {
            await YieldToLowPriorityAsync(null).ConfigureAwait(false);
            return await DecodeCoreAsync(bytes, decodePixelWidth, ct).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<BitmapImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration ctr = ct.Register(static state =>
        {
            var (completion, token) = ((TaskCompletionSource<BitmapImage>, CancellationToken))state!;
            completion.TrySetCanceled(token);
        }, (tcs, ct));

        bool enqueued = dispatcher.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            if (ct.IsCancellationRequested || tcs.Task.IsCompleted)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                BitmapImage bitmap = await DecodeCoreAsync(bytes, decodePixelWidth, ct);
                tcs.TrySetResult(bitmap);
            }
            catch (OperationCanceledException ex)
            {
                tcs.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!enqueued)
        {
            ct.ThrowIfCancellationRequested();
            await YieldToLowPriorityAsync(null).ConfigureAwait(false);
            return await DecodeCoreAsync(bytes, decodePixelWidth, ct).ConfigureAwait(false);
        }

        return await tcs.Task.WaitAsync(UiDecodeTimeout, ct).ConfigureAwait(false);
    }

    private static async Task<BitmapImage> DecodeCoreAsync(byte[] bytes, int decodePixelWidth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var mem = new MemoryStream(bytes, writable: false);
        using IRandomAccessStream randomAccessStream = mem.AsRandomAccessStream();
        var bitmap = new BitmapImage();
        if (decodePixelWidth > 0)
        {
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.DecodePixelType = DecodePixelType.Physical;
        }

        await bitmap.SetSourceAsync(randomAccessStream).AsTask(ct);
        ct.ThrowIfCancellationRequested();
        return bitmap;
    }

    private static async Task YieldToLowPriorityAsync(DispatcherQueue? dispatcher)
    {
        if (dispatcher is null)
        {
            await Task.Yield();
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult(true)))
        {
            await Task.Yield();
            return;
        }

        await tcs.Task.ConfigureAwait(false);
    }

    private static bool TryGetCached(string key, out BitmapImage? bitmap)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    private static void QueueDiskCachePrune()
    {
        if (Interlocked.CompareExchange(ref _diskCachePruneRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                PruneDiskCache();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _diskCachePruneRunning, 0);
            }
        });
    }

    private static void PruneDiskCache()
    {
        if (!Directory.Exists(ThumbCacheDirectory))
        {
            return;
        }

        var files = new List<DiskCacheFile>();
        long totalBytes = 0;
        foreach (string path in Directory.EnumerateFiles(ThumbCacheDirectory, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    continue;
                }

                long length = info.Length;
                files.Add(new DiskCacheFile(info, length, info.LastAccessTimeUtc, info.LastWriteTimeUtc));
                totalBytes += length;
            }
            catch
            {
            }
        }

        if (files.Count <= DiskCacheMaxFiles && totalBytes <= DiskCacheMaxBytes)
        {
            return;
        }

        files.Sort(static (left, right) =>
        {
            int comparison = left.LastAccessUtc.CompareTo(right.LastAccessUtc);
            return comparison != 0 ? comparison : left.LastWriteUtc.CompareTo(right.LastWriteUtc);
        });

        int remainingCount = files.Count;
        foreach (DiskCacheFile file in files)
        {
            if (remainingCount <= DiskCacheTargetFiles && totalBytes <= DiskCacheTargetBytes)
            {
                break;
            }

            try
            {
                file.Info.Delete();
                remainingCount--;
                totalBytes -= file.Length;
            }
            catch
            {
                // Skip files that are currently in use.
            }
        }
    }

    private static void AddOrUpdateCache(string key, string fastPathKey, BitmapImage bitmap)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                existing.Value.Bitmap = bitmap;
                FastPathToCacheKey[fastPathKey] = key;
                Lru.Remove(existing);
                Lru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, fastPathKey, bitmap));
            Lru.AddFirst(node);
            Cache[key] = node;
            FastPathToCacheKey[fastPathKey] = key;

            while (Cache.Count > MaxCacheEntries && Lru.Last is { } oldest)
            {
                Lru.RemoveLast();
                Cache.Remove(oldest.Value.Key);
                if (FastPathToCacheKey.TryGetValue(oldest.Value.FastPathKey, out string? mappedKey) &&
                    string.Equals(mappedKey, oldest.Value.Key, StringComparison.OrdinalIgnoreCase))
                {
                    FastPathToCacheKey.Remove(oldest.Value.FastPathKey);
                }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private readonly record struct PreparedLoad(
        string? CacheKey,
        string? FastPathKey,
        byte[]? Bytes,
        bool IsPreScaledThumb,
        BitmapImage? CachedBitmap,
        ThumbnailLoadStatus Status);

    private readonly record struct DiskCacheFile(
        FileInfo Info,
        long Length,
        DateTime LastAccessUtc,
        DateTime LastWriteUtc);

    private sealed class CacheEntry(string key, string fastPathKey, BitmapImage bitmap)
    {
        public string Key { get; } = key;

        public string FastPathKey { get; } = fastPathKey;

        public BitmapImage Bitmap { get; set; } = bitmap;
    }
}
