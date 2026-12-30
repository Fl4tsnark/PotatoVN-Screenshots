using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace PotatoVN.ScreenshotAlbum.UI;

internal sealed class ViewportLazyLoader : IDisposable
{
    private const double PreloadAbove = 600;
    private const double PreloadBelow = 1200;
    private const int IntermediateScrollDebounceMilliseconds = 40;
    private const int SettledScrollDebounceMilliseconds = 16;
    private const int FollowUpDebounceMilliseconds = 16;
    private const int IdlePrewarmDelayMilliseconds = 45;
    private const int MaxLoadsPerPass = 15;
    private const int IdlePrewarmBatchSize = 2;
    private const int IdlePrewarmFastCacheBatch = 24;
    private const int MaxLayoutRetries = 20;

    private readonly ScrollViewer _scrollViewer;
    private readonly Func<bool>? _isActive;
    private readonly bool _enableIdlePrewarm;
    private readonly int _maxIdlePrewarmCount;
    private readonly List<PendingThumb> _pending = new();
    private readonly List<PendingThumb> _inFlight = new();
    private CancellationTokenSource? _batchCts;
    private DispatcherQueueTimer? _debounceTimer;
    private long _batchId;
    private int _idlePrewarmedCount;
    private bool _isScrollingIntermediate;
    private bool _checkScheduled;
    private bool _disposed;
    private int _layoutRetryCount;

    public ViewportLazyLoader(
        ScrollViewer scrollViewer,
        Func<bool>? isActive = null,
        bool enableIdlePrewarm = false,
        int maxIdlePrewarmCount = 420)
    {
        _scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
        _isActive = isActive;
        _enableIdlePrewarm = enableIdlePrewarm;
        _maxIdlePrewarmCount = Math.Max(0, maxIdlePrewarmCount);
        _scrollViewer.ViewChanged += OnViewChanged;
        _scrollViewer.SizeChanged += OnSizeChanged;
    }

    public void Register(
        FrameworkElement anchor,
        Image image,
        FontIcon placeholder,
        string path,
        int decodePixelWidth,
        Action<ThumbnailLoadStatus>? onLoadFailed = null,
        Action? onLoaded = null)
    {
        if (_disposed || anchor is null || image is null || placeholder is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _pending.Add(new PendingThumb(anchor, image, placeholder, path, decodePixelWidth, onLoadFailed, onLoaded));
    }

    public void Reset(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }

        CancelBatch();
        _inFlight.Clear();
        _pending.Clear();
        _idlePrewarmedCount = 0;
        _isScrollingIntermediate = false;
        _layoutRetryCount = 0;
        _debounceTimer?.Stop();
        _batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    }

    public void Pause()
    {
        if (_disposed)
        {
            return;
        }

        CancelBatch();
        RequeueInFlight();
        _isScrollingIntermediate = false;
        _debounceTimer?.Stop();
    }

    public void Resume(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }

        CancelBatch();
        RequeueInFlight();
        _isScrollingIntermediate = false;
        _batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _layoutRetryCount = 0;
        Kick();
    }

    public void Kick()
    {
        if (_disposed || !IsActive() || _pending.Count == 0)
        {
            return;
        }

        _layoutRetryCount = 0;
        ScheduleLowPriorityCheck();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _scrollViewer.ViewChanged -= OnViewChanged;
        _scrollViewer.SizeChanged -= OnSizeChanged;
        if (_debounceTimer is not null)
        {
            _debounceTimer.Stop();
            _debounceTimer.Tick -= OnDebounceTick;
            _debounceTimer = null;
        }

        CancelBatch();
        _inFlight.Clear();
        _pending.Clear();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        _isScrollingIntermediate = e.IsIntermediate;
        if (_disposed || !IsActive() || _pending.Count == 0)
        {
            return;
        }

        _layoutRetryCount = 0;
        RestartDebounce(e.IsIntermediate
            ? IntermediateScrollDebounceMilliseconds
            : SettledScrollDebounceMilliseconds);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || !IsActive() || _pending.Count == 0)
        {
            return;
        }

        _layoutRetryCount = 0;
        ScheduleLowPriorityCheck();
    }

    private void OnDebounceTick(DispatcherQueueTimer sender, object args)
    {
        if (!_disposed)
        {
            CheckVisibleItems();
        }
    }

    private void RestartDebounce(int delayMilliseconds)
    {
        if (_disposed || _pending.Count == 0)
        {
            return;
        }

        DispatcherQueue? dispatcher = _scrollViewer.DispatcherQueue;
        if (dispatcher is null)
        {
            CheckVisibleItems();
            return;
        }

        EnsureDebounceTimer(dispatcher);
        if (_debounceTimer is null)
        {
            ScheduleLowPriorityCheck();
            return;
        }

        _debounceTimer.Stop();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMilliseconds));
        _debounceTimer.Start();
    }

    private void EnsureDebounceTimer(DispatcherQueue dispatcher)
    {
        if (_debounceTimer is not null)
        {
            return;
        }

        DispatcherQueueTimer timer = dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(SettledScrollDebounceMilliseconds);
        timer.IsRepeating = false;
        timer.Tick += OnDebounceTick;
        _debounceTimer = timer;
    }

    private void ScheduleLowPriorityCheck()
    {
        if (_disposed || _checkScheduled || _pending.Count == 0)
        {
            return;
        }

        DispatcherQueue? dispatcher = _scrollViewer.DispatcherQueue;
        if (dispatcher is null)
        {
            CheckVisibleItems();
            return;
        }

        _checkScheduled = true;
        bool enqueued = dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _checkScheduled = false;
            if (!_disposed)
            {
                CheckVisibleItems();
            }
        });

        if (!enqueued)
        {
            _checkScheduled = false;
        }
    }

    private void CheckVisibleItems()
    {
        if (_disposed || !IsActive() || _pending.Count == 0)
        {
            return;
        }

        CancellationTokenSource? batch = _batchCts;
        if (batch is null || batch.IsCancellationRequested)
        {
            return;
        }

        double viewportHeight = _scrollViewer.ViewportHeight;
        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            viewportHeight = _scrollViewer.ActualHeight;
        }

        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            ScheduleLayoutRetry();
            return;
        }

        const double minY = -PreloadAbove;
        double maxY = viewportHeight + PreloadBelow;
        bool needsLayoutRetry = false;
        bool allowIdlePrewarm = _enableIdlePrewarm &&
                                !_isScrollingIntermediate &&
                                _inFlight.Count == 0 &&
                                _idlePrewarmedCount < _maxIdlePrewarmCount;
        var visibleCandidates = new List<LoadCandidate>(_pending.Count);
        var preloadCandidates = new List<LoadCandidate>(_pending.Count);
        List<LoadCandidate>? offscreenCandidates = allowIdlePrewarm
            ? new List<LoadCandidate>(_pending.Count)
            : null;

        for (int index = 0; index < _pending.Count; index++)
        {
            PendingThumb pending = _pending[index];
            double top;
            double height;
            try
            {
                GeneralTransform transform = pending.Anchor.TransformToVisual(_scrollViewer);
                Point origin = transform.TransformPoint(new Point(0, 0));
                top = origin.Y;
                height = pending.Anchor.ActualHeight;
            }
            catch
            {
                needsLayoutRetry = true;
                continue;
            }

            if (double.IsNaN(top) || height <= 0)
            {
                needsLayoutRetry = true;
                continue;
            }

            double bottom = top + height;
            if (bottom > 0 && top < viewportHeight)
            {
                visibleCandidates.Add(new LoadCandidate(index, top, 0));
            }
            else if (bottom >= minY && top <= maxY)
            {
                double distance = top >= viewportHeight
                    ? top - viewportHeight
                    : -bottom;
                preloadCandidates.Add(new LoadCandidate(index, top, distance));
            }
            else if (offscreenCandidates is not null)
            {
                double distance = top >= viewportHeight
                    ? top - viewportHeight
                    : -bottom;
                offscreenCandidates.Add(new LoadCandidate(index, top, distance));
            }
        }

        if (visibleCandidates.Count == 0 &&
            preloadCandidates.Count == 0 &&
            (offscreenCandidates is null || offscreenCandidates.Count == 0))
        {
            if (needsLayoutRetry && _pending.Count > 0)
            {
                ScheduleLayoutRetry();
            }
            else
            {
                _layoutRetryCount = 0;
            }

            return;
        }

        visibleCandidates.Sort(static (left, right) => left.Top.CompareTo(right.Top));
        preloadCandidates.Sort(static (left, right) => left.Distance.CompareTo(right.Distance));

        int capacity = MaxLoadsPerPass;
        var indicesToRemove = new List<int>();
        var toLoad = new List<PendingThumb>();
        int remainingVisibleUncached = 0;

        bool TryHydrateFromCache(PendingThumb pending)
        {
            if (pending.DecodePixelWidth > 0 &&
                ThumbnailLoader.TryGetCachedFast(pending.Path, pending.DecodePixelWidth, out BitmapImage? cached) &&
                cached is not null)
            {
                pending.Image.Source = cached;
                pending.OnLoaded?.Invoke();
                pending.Placeholder.Visibility = Visibility.Collapsed;
                return true;
            }

            return false;
        }

        foreach (LoadCandidate candidate in visibleCandidates)
        {
            PendingThumb pending = _pending[candidate.Index];
            if (TryHydrateFromCache(pending))
            {
                indicesToRemove.Add(candidate.Index);
                continue;
            }

            if (toLoad.Count < capacity)
            {
                indicesToRemove.Add(candidate.Index);
                toLoad.Add(pending);
            }
            else
            {
                remainingVisibleUncached++;
            }
        }

        bool visibleDeferred = remainingVisibleUncached > 0;
        foreach (LoadCandidate candidate in preloadCandidates)
        {
            PendingThumb pending = _pending[candidate.Index];
            if (TryHydrateFromCache(pending))
            {
                indicesToRemove.Add(candidate.Index);
                continue;
            }

            if (toLoad.Count < capacity)
            {
                indicesToRemove.Add(candidate.Index);
                toLoad.Add(pending);
            }
        }

        bool moreIdlePrewarmPending = false;
        if (toLoad.Count == 0 &&
            !visibleDeferred &&
            offscreenCandidates is { Count: > 0 } &&
            allowIdlePrewarm)
        {
            offscreenCandidates.Sort(static (left, right) => left.Distance.CompareTo(right.Distance));
            int fastHydrated = 0;
            int asyncBudget = Math.Min(IdlePrewarmBatchSize, _maxIdlePrewarmCount - _idlePrewarmedCount);
            foreach (LoadCandidate candidate in offscreenCandidates)
            {
                if (fastHydrated >= IdlePrewarmFastCacheBatch)
                {
                    moreIdlePrewarmPending = true;
                    break;
                }

                PendingThumb pending = _pending[candidate.Index];
                if (TryHydrateFromCache(pending))
                {
                    indicesToRemove.Add(candidate.Index);
                    fastHydrated++;
                    continue;
                }

                if (toLoad.Count < asyncBudget)
                {
                    indicesToRemove.Add(candidate.Index);
                    toLoad.Add(pending);
                    _idlePrewarmedCount++;
                }
                else if (_idlePrewarmedCount < _maxIdlePrewarmCount)
                {
                    moreIdlePrewarmPending = true;
                    break;
                }
            }
        }

        if (indicesToRemove.Count > 0)
        {
            indicesToRemove.Sort(static (left, right) => right.CompareTo(left));
            foreach (int removeIndex in indicesToRemove)
            {
                _pending.RemoveAt(removeIndex);
            }
        }

        if (toLoad.Count > 0)
        {
            long currentBatchId = _batchId;
            foreach (PendingThumb pending in toLoad)
            {
                _inFlight.Add(pending);
                _ = LoadIntoAsync(pending, batch.Token, currentBatchId);
            }
        }

        if (visibleDeferred)
        {
            RestartDebounce(FollowUpDebounceMilliseconds);
        }
        else if (needsLayoutRetry && _pending.Count > 0)
        {
            ScheduleLayoutRetry();
        }
        else if (moreIdlePrewarmPending && toLoad.Count == 0 && _pending.Count > 0)
        {
            RestartDebounce(IdlePrewarmDelayMilliseconds);
        }
        else
        {
            _layoutRetryCount = 0;
        }
    }

    private void ScheduleLayoutRetry()
    {
        if (_disposed || _pending.Count == 0 || _layoutRetryCount >= MaxLayoutRetries)
        {
            return;
        }

        _layoutRetryCount++;
        RestartDebounce(SettledScrollDebounceMilliseconds);
    }

    private async Task LoadIntoAsync(PendingThumb pending, CancellationToken ct, long batchId)
    {
        try
        {
            if (ct.IsCancellationRequested || batchId != _batchId)
            {
                return;
            }

            ThumbnailLoadResult result = await ThumbnailLoader.LoadWithStatusAsync(pending.Path, pending.DecodePixelWidth, ct);
            if (ct.IsCancellationRequested || batchId != _batchId || _disposed)
            {
                return;
            }

            if (result.Bitmap is not null)
            {
                pending.Image.Source = result.Bitmap;
                pending.OnLoaded?.Invoke();
                pending.Placeholder.Visibility = Visibility.Collapsed;
                return;
            }

            if (result.Status == ThumbnailLoadStatus.Missing)
            {
                pending.OnLoadFailed?.Invoke(ThumbnailLoadStatus.Missing);
                return;
            }

            RetryPending(pending, ThumbnailLoadStatus.InvalidImage, ct, batchId);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            RetryPending(pending, ThumbnailLoadStatus.InvalidImage, ct, batchId);
        }
        finally
        {
            if (!_disposed && batchId == _batchId)
            {
                _inFlight.Remove(pending);
                if (_inFlight.Count == 0 &&
                    _pending.Count > 0 &&
                    _enableIdlePrewarm &&
                    _idlePrewarmedCount < _maxIdlePrewarmCount &&
                    !_isScrollingIntermediate &&
                    IsActive())
                {
                    RestartDebounce(IdlePrewarmDelayMilliseconds);
                }
            }
        }
    }

    private void RetryPending(PendingThumb pending, ThumbnailLoadStatus failStatus, CancellationToken ct, long batchId)
    {
        if (_disposed || ct.IsCancellationRequested || batchId != _batchId)
        {
            return;
        }

        if (pending.Attempts >= 1)
        {
            pending.OnLoadFailed?.Invoke(failStatus);
            return;
        }

        _pending.Add(pending with { Attempts = pending.Attempts + 1 });
        Kick();
    }

    private void RequeueInFlight()
    {
        if (_inFlight.Count == 0)
        {
            return;
        }

        foreach (PendingThumb pending in _inFlight)
        {
            if (pending.Image.Source is null)
            {
                _pending.Add(pending);
            }
        }

        _inFlight.Clear();
    }

    private void CancelBatch()
    {
        _batchId++;
        if (_batchCts is null)
        {
            return;
        }

        try
        {
            _batchCts.Cancel();
            _batchCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _batchCts = null;
        }
    }

    private bool IsActive() => _isActive is null || _isActive();

    private sealed record PendingThumb(
        FrameworkElement Anchor,
        Image Image,
        FontIcon Placeholder,
        string Path,
        int DecodePixelWidth,
        Action<ThumbnailLoadStatus>? OnLoadFailed = null,
        Action? OnLoaded = null,
        int Attempts = 0);

    private readonly record struct LoadCandidate(int Index, double Top, double Distance);
}
