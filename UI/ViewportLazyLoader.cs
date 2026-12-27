using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace PotatoVN.ScreenshotAlbum.UI;

internal sealed class ViewportLazyLoader : IDisposable
{
    private const double PreloadAbove = 260;
    private const double PreloadBelow = 480;
    private const int IntermediateScrollDebounceMilliseconds = 180;
    private const int SettledScrollDebounceMilliseconds = 30;
    private const int FollowUpDebounceMilliseconds = 30;
    private const int MaxLoadsPerPass = 6;
    private const int MaxLayoutRetries = 20;

    private readonly ScrollViewer _scrollViewer;
    private readonly Func<bool>? _isActive;
    private readonly List<PendingThumb> _pending = new();
    private CancellationTokenSource? _batchCts;
    private DispatcherQueueTimer? _debounceTimer;
    private bool _checkScheduled;
    private bool _disposed;
    private int _layoutRetryCount;

    public ViewportLazyLoader(ScrollViewer scrollViewer, Func<bool>? isActive = null)
    {
        _scrollViewer = scrollViewer ?? throw new ArgumentNullException(nameof(scrollViewer));
        _isActive = isActive;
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
        _pending.Clear();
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
        _debounceTimer?.Stop();
    }

    public void Resume(CancellationToken ct)
    {
        if (_disposed)
        {
            return;
        }

        CancelBatch();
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
        _pending.Clear();
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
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
        var visibleCandidates = new List<LoadCandidate>(_pending.Count);
        var preloadCandidates = new List<LoadCandidate>(_pending.Count);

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
        }

        if (visibleCandidates.Count == 0 && preloadCandidates.Count == 0)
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
        var selected = new List<LoadCandidate>(Math.Min(capacity, visibleCandidates.Count + preloadCandidates.Count));
        foreach (LoadCandidate candidate in visibleCandidates)
        {
            if (selected.Count >= capacity)
            {
                break;
            }

            selected.Add(candidate);
        }

        bool visibleDeferred = selected.Count < visibleCandidates.Count;
        foreach (LoadCandidate candidate in preloadCandidates)
        {
            if (selected.Count >= capacity)
            {
                break;
            }

            selected.Add(candidate);
        }

        if (selected.Count > 0)
        {
            var toLoad = new List<PendingThumb>(selected.Count);
            foreach (LoadCandidate candidate in selected)
            {
                toLoad.Add(_pending[candidate.Index]);
            }

            selected.Sort(static (left, right) => right.Index.CompareTo(left.Index));
            foreach (LoadCandidate candidate in selected)
            {
                _pending.RemoveAt(candidate.Index);
            }

            foreach (PendingThumb pending in toLoad)
            {
                _ = LoadIntoAsync(pending, batch.Token);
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

    private async Task LoadIntoAsync(PendingThumb pending, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            ThumbnailLoadResult result = await ThumbnailLoader.LoadWithStatusAsync(pending.Path, pending.DecodePixelWidth, ct);
            if (ct.IsCancellationRequested)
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

            RetryPending(pending, ThumbnailLoadStatus.InvalidImage, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            RetryPending(pending, ThumbnailLoadStatus.InvalidImage, ct);
        }
    }

    private void RetryPending(PendingThumb pending, ThumbnailLoadStatus failStatus, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested)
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

    private void CancelBatch()
    {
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
