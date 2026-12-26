using System.Collections.Concurrent;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Storage;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Watches the Magpie screenshot directory and feeds new files into the archive pipeline.
/// Deduplicates in-flight paths, honours <see cref="AlbumSettings.AutoArchiveEnabled"/> and
/// <see cref="AlbumSettings.FileNamePatterns"/>, and stays idle (with retry) until the directory exists.
/// </summary>
internal sealed class ScreenshotWatcherService : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(20);

    private readonly IPotatoVnApi _hostApi;
    private readonly AlbumStore _store;
    private readonly GameSessionMonitor _monitor;
    private readonly HostGameCatalog _catalog;
    private readonly ScreenshotArchiveService _archive;
    private readonly Action<InfoBarSeverity, string> _log;

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Task, byte> _inFlightTasks = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _suppressedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();

    private FileSystemWatcher? _watcher;
    private Timer? _retryTimer;
    private AlbumSettings _settings;
    private string? _currentWatchDirectory;
    private bool _disposed;

    public ScreenshotWatcherService(
        IPotatoVnApi hostApi,
        AlbumStore store,
        GameSessionMonitor monitor,
        HostGameCatalog catalog,
        ScreenshotArchiveService archive,
        Action<InfoBarSeverity, string> log)
    {
        _hostApi = hostApi;
        _store = store;
        _monitor = monitor;
        _catalog = catalog;
        _archive = archive;
        _log = log;
        _settings = store.LoadSettings();
    }

    public string? CurrentWatchDirectory
    {
        get
        {
            lock (_gate)
            {
                return _currentWatchDirectory;
            }
        }
    }

    public bool IsWatching
    {
        get
        {
            lock (_gate)
            {
                return _watcher is not null;
            }
        }
    }

    public void SuppressPathBriefly(string path, TimeSpan? duration = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string key = NormalizePath(path);
        TimeSpan effectiveDuration = duration ?? TimeSpan.FromSeconds(10);
        if (effectiveDuration <= TimeSpan.Zero)
        {
            _suppressedPaths.TryRemove(key, out _);
            return;
        }

        _suppressedPaths[key] = DateTimeOffset.UtcNow.Add(effectiveDuration);
    }

    public async Task WaitForInFlightAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return;
        }

        Task[] tasks = _inFlightTasks.Keys.ToArray();
        if (tasks.Length == 0)
        {
            return;
        }

        Task all = Task.WhenAll(tasks);
        Task completed = await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed == all)
        {
            try
            {
                await all.ConfigureAwait(false);
            }
            catch
            {
                // In-flight tasks handle their own errors; waiting is best-effort.
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _settings = _store.LoadSettings();
            StartWatcherLocked();
        }
    }

    public void Restart()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _settings = _store.LoadSettings();
            StartWatcherLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopWatcherLocked();
            StopRetryTimerLocked();
            _currentWatchDirectory = null;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors during teardown.
        }
    }

    private void StartWatcherLocked()
    {
        StopRetryTimerLocked();
        StopWatcherLocked();
        _currentWatchDirectory = null;

        if (_disposed)
        {
            return;
        }

        if (!_settings.AutoArchiveEnabled)
        {
            _log(InfoBarSeverity.Informational, "自动归档已关闭，监视器待命。");
            return;
        }

        string directory;
        try
        {
            directory = _store.ResolveWatchDirectory(_settings);
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"解析监视目录失败: {ex.Message}");
            return;
        }

        _currentWatchDirectory = string.IsNullOrWhiteSpace(directory) ? null : directory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            _log(InfoBarSeverity.Warning, $"监视目录尚不存在，稍后自动重试: {directory}");
            EnsureRetryTimerLocked();
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };
            watcher.Created += OnWatcherCreated;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _log(InfoBarSeverity.Success, $"开始监视截图目录: {directory}");
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"启动目录监视失败: {ex.Message}");
            EnsureRetryTimerLocked();
        }
    }

    private void StopWatcherLocked()
    {
        if (_watcher is null)
        {
            return;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnWatcherCreated;
            _watcher.Renamed -= OnWatcherRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
        }
        catch
        {
            // Ignore watcher disposal errors.
        }
        finally
        {
            _watcher = null;
        }
    }

    private void EnsureRetryTimerLocked()
    {
        _retryTimer ??= new Timer(OnRetryTick, null, RetryInterval, RetryInterval);
    }

    private void StopRetryTimerLocked()
    {
        if (_retryTimer is null)
        {
            return;
        }

        try
        {
            _retryTimer.Dispose();
        }
        catch
        {
            // Ignore timer disposal errors.
        }
        finally
        {
            _retryTimer = null;
        }
    }

    private void ScheduleRestartLocked(TimeSpan delay)
    {
        StopRetryTimerLocked();
        _retryTimer = new Timer(OnRetryTick, null, delay, Timeout.InfiniteTimeSpan);
    }

    private void OnRetryTick(object? state)
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null)
            {
                StopRetryTimerLocked();
                return;
            }

            _settings = _store.LoadSettings();
            StartWatcherLocked();
        }
    }

    private void OnWatcherCreated(object sender, FileSystemEventArgs e)
    {
        QueueProcessing(e.FullPath);
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        QueueProcessing(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        string detail;
        try
        {
            detail = e.GetException().Message;
        }
        catch
        {
            detail = "未知错误";
        }

        _log(InfoBarSeverity.Warning, $"截图目录监视发生错误，将在 2 秒后自动重启: {detail}");

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopWatcherLocked();
            ScheduleRestartLocked(TimeSpan.FromSeconds(2));
        }
    }

    private void QueueProcessing(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (IsPathSuppressed(path))
        {
            return;
        }

        if (!_inFlight.TryAdd(path, 0))
        {
            return;
        }

        CancellationToken token = _cts.Token;
        Task task = Task.Run(async () =>
        {
            try
            {
                await ProcessFileAsync(path, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on uninstall.
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"处理截图失败: {Path.GetFileName(path)} - {ex.Message}");
            }
            finally
            {
                _inFlight.TryRemove(path, out _);
            }
        });
        _inFlightTasks[task] = 0;
        _ = task.ContinueWith(
            completedTask =>
            {
                _inFlightTasks.TryRemove(completedTask, out _);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ProcessFileAsync(string path, CancellationToken ct)
    {
        AlbumSettings settings;
        lock (_gate)
        {
            settings = _settings;
        }

        if (settings is null || !settings.AutoArchiveEnabled)
        {
            return;
        }

        try
        {
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !File.Exists(path))
        {
            return;
        }

        if (IsPathSuppressed(path))
        {
            return;
        }

        string fileName = Path.GetFileName(path);
        bool isCustomPreset = string.Equals(
            settings.CapturePreset,
            CapturePresets.Custom,
            StringComparison.OrdinalIgnoreCase);
        bool isMagpieAndWindowsPreset = string.Equals(
            settings.CapturePreset,
            CapturePresets.MagpieAndWindowsInGame,
            StringComparison.OrdinalIgnoreCase);
        bool isDefaultMagpieFile = ScreenshotArchiveService.MatchesWildcardPatterns(
            fileName,
            AlbumSettings.DefaultFileNamePatterns);
        bool requireGameResolution = false;
        bool allowFileNameFallback = false;

        if (isCustomPreset)
        {
            if (!ScreenshotArchiveService.MatchesWildcardPatterns(fileName, settings.FileNamePatterns))
            {
                return;
            }
        }
        else if (!isDefaultMagpieFile)
        {
            if (!ScreenshotArchiveService.IsSupportedImageFileName(fileName))
            {
                return;
            }

            if (isMagpieAndWindowsPreset)
            {
                requireGameResolution = true;
                allowFileNameFallback = !ScreenshotArchiveService.IsKnownOtherToolScreenshot(fileName);
            }
            else
            {
                if (ScreenshotArchiveService.IsKnownOtherToolScreenshot(fileName))
                {
                    return;
                }

                requireGameResolution = true;
                allowFileNameFallback = true;
            }
        }

        List<HostGameInfo> games;
        try
        {
            games = _catalog.Extract(_hostApi);
        }
        catch
        {
            games = new List<HostGameInfo>();
        }

        (HostGameInfo? game, string attributionSource) = _monitor.ResolveCurrentGame(settings, games);
        if (game is null && allowFileNameFallback)
        {
            HostGameInfo? byName = ScreenshotArchiveService.TryMatchGameByFileName(fileName, games);
            if (byName is not null)
            {
                game = byName;
                attributionSource = AttributionSources.FileNameMatch;
            }
        }

        if (requireGameResolution && game is null)
        {
            return;
        }

        if (ct.IsCancellationRequested || !File.Exists(path))
        {
            return;
        }

        await _archive.ArchiveFileAsync(path, game, attributionSource, settings, ct).ConfigureAwait(false);
    }

    private bool IsPathSuppressed(string path)
    {
        string key = NormalizePath(path);
        if (!_suppressedPaths.TryGetValue(key, out DateTimeOffset until))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow <= until)
        {
            return true;
        }

        _suppressedPaths.TryRemove(key, out _);
        return false;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
