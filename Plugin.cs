using System.Runtime.Versioning;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Contracts.PluginUi;
using GalgameManager.WinApp.Base.Models;
using GalgameManager.WinApp.Base.Models.Plugin;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Services;
using PotatoVN.ScreenshotAlbum.Storage;
using PotatoVN.ScreenshotAlbum.UI;

#if !WINDOWS
[assembly: SupportedOSPlatform("windows10.0.19041.0")]
#endif

namespace PotatoVN.ScreenshotAlbum;

public sealed class Plugin : IPlugin, IPluginSetting
{
    public static readonly Guid PluginId = new("a84c2f6e-91b7-4e3a-8c52-3d9f7b1e4a06");
    public const string SidebarButtonId = "potatovn-screenshot-album-v1";
    public const string PluginDisplayName = "截图管理";
    public const string SidebarButtonText = "截图";
    public const string PluginDescription = "自动按游戏归档 Magpie 及常见工具截图，支持相册浏览与截图整理。";

    private static IPotatoVnApi? _hostApi;
    private static AlbumStore _store = new();
    private static HostGameCatalog _catalog = new();
    private static GameSessionMonitor? _monitor;
    private static ScreenshotArchiveService? _archive;
    private static ScreenshotWatcherService? _watcher;
    private static HistoryMatcherService? _historyMatcher;

    internal static IPotatoVnApi? HostApi => _hostApi;

    internal static AlbumStore Store => _store;

    internal static HostGameCatalog Catalog => _catalog;

    internal static GameSessionMonitor? Monitor => _monitor;

    internal static ScreenshotArchiveService? Archive => _archive;

    internal static ScreenshotWatcherService? Watcher => _watcher;

    internal static HistoryMatcherService? HistoryMatcher => _historyMatcher;

    public PluginInfo Info { get; } = new()
    {
        Id = PluginId,
        Name = PluginDisplayName,
        Description = PluginDescription
    };

    public Task InitializeAsync(IPotatoVnApi hostApi)
    {
        ArgumentNullException.ThrowIfNull(hostApi);
        _hostApi = hostApi;
        _store = new AlbumStore();
        _catalog = new HostGameCatalog();

        try
        {
            if (!File.Exists(_store.SettingsFilePath))
            {
                AlbumSettings settings = _store.LoadSettings();
                _store.SaveSettings(settings);
            }
        }
        catch
        {
            // Persisting defaults is best-effort.
        }

        _monitor = new GameSessionMonitor(hostApi, SafeLog);
        _archive = new ScreenshotArchiveService(_store, SafeLog);
        _archive.IndexChanged += ScreenshotAlbumPage.InvalidateCache;
        _historyMatcher = new HistoryMatcherService(hostApi, _store, _catalog, _archive);
        _watcher = new ScreenshotWatcherService(hostApi, _store, _monitor, _catalog, _archive, SafeLog);

        _monitor.Start();
        _watcher.Start();

        // InitializeAsync runs on a background thread; sidebar registration must be marshaled to UI.
        hostApi.InvokeOnMainThread(() =>
        {
            try
            {
                var sidebarButton = new SidebarButtonInfo
                {
                    Id = SidebarButtonId,
                    Text = SidebarButtonText,
                    Placement = SidebarButtonPlacement.Menu,
                    FluentGlyph = "&#xE91B;",
                    FallbackGlyph = "\uE91B"
                };

                hostApi.RegisterSidebarButton(sidebarButton, () =>
                {
                    NavigateToAlbumPage(hostApi);
                    return Task.CompletedTask;
                });
            }
            catch (Exception ex)
            {
                SafeLog(InfoBarSeverity.Error, $"注册侧边栏入口失败: {ex.Message}");
            }
        });

        return Task.CompletedTask;
    }

    internal static void ApplyUpdatedSettings(AlbumSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        Store.SaveSettings(updated);
        ScreenshotAlbumPage.InvalidateCache();
        Watcher?.Restart();
    }

    internal static AlbumSettings UpdateSettings(Action<AlbumSettings> mutator, bool restartWatcher = true)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        AlbumSettings updated = Store.UpdateSettings(mutator);
        ScreenshotAlbumPage.InvalidateCache();
        if (restartWatcher)
        {
            Watcher?.Restart();
        }

        return updated;
    }

    public FrameworkElement CreateSettingUi()
    {
        return SettingsPanelFactory.Create(_store, SafeLog);
    }

    public async Task OnUninstallAsync(bool deleteData, Action<TimeSpan> extendWaitHandler, CancellationToken cts)
    {
        cts.ThrowIfCancellationRequested();

        try
        {
            if (_archive is not null)
            {
                _archive.IndexChanged -= ScreenshotAlbumPage.InvalidateCache;
            }
        }
        catch
        {
        }

        ScreenshotWatcherService? watcher = _watcher;
        try
        {
            watcher?.Dispose();
        }
        catch
        {
            // Ignore watcher teardown errors.
        }

        try
        {
            extendWaitHandler(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Best-effort extension of the host uninstall wait timeout.
        }

        if (watcher is not null)
        {
            try
            {
                await watcher.WaitForInFlightAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort wait for in-flight file operations.
            }
        }

        try
        {
            _monitor?.Stop();
        }
        catch
        {
            // Ignore monitor teardown errors.
        }

        IPotatoVnApi? hostApi = _hostApi;
        if (hostApi is not null)
        {
            var uiTeardownDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                hostApi.InvokeOnMainThread(() =>
                {
                    try
                    {
                        ScreenshotAlbumPage.CloseActiveInstances();
                        ThumbnailLoader.Clear();
                        hostApi.UnregisterSidebarButton(SidebarButtonId);
                    }
                    catch
                    {
                        // Ignore UI teardown errors during uninstall.
                    }
                    finally
                    {
                        uiTeardownDone.TrySetResult(true);
                    }
                });

                try
                {
                    await uiTeardownDone.Task.WaitAsync(TimeSpan.FromSeconds(2), cts).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort wait so CleanupOnUninstall runs after UI teardown when main thread is responsive.
                }
            }
            catch
            {
                try
                {
                    ScreenshotAlbumPage.CloseActiveInstances();
                }
                catch
                {
                    // Ignore UI teardown errors during shutdown.
                }

                ThumbnailLoader.Clear();
            }
        }
        else
        {
            ThumbnailLoader.Clear();
        }

        try
        {
            _store.CleanupOnUninstall(deleteData);
        }
        catch
        {
            // Ignore data cleanup errors.
        }
    }

    internal static void NavigateToAlbumPage()
    {
        if (_hostApi is { } hostApi)
        {
            NavigateToAlbumPage(hostApi);
        }
    }

    internal static void NavigateToAlbumPage(IPotatoVnApi hostApi)
    {
        try
        {
            hostApi.InvokeOnMainThread(() =>
            {
                try
                {
                    hostApi.NavigateTo(typeof(ScreenshotAlbumPage), PluginDisplayName, null, false);
                }
                catch (Exception ex)
                {
                    SafeLog(InfoBarSeverity.Error, $"打开截图管理页面失败: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            SafeLog(InfoBarSeverity.Error, $"打开截图管理页面失败: {ex.Message}");
        }
    }

    internal static void SafeLog(InfoBarSeverity severity, string message)
    {
        try
        {
            _hostApi?.Log(severity, $"[{PluginDisplayName}] {message}");
        }
        catch
        {
            // Never throw from logging.
        }
    }
}
