using System.Diagnostics;
using System.Globalization;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Services;
using Windows.System;

namespace PotatoVN.ScreenshotAlbum.UI;

internal sealed class HistoryOrganizerOverlay : Grid
{
    private readonly Func<ContentDialog, Task<ContentDialogResult>> _showDialog;
    private readonly Action<bool> _closed;
    private readonly Action<InfoBarSeverity, string> _log;
    private readonly TextBlock _titleText;
    private readonly TextBlock _sourceSubtitle;
    private readonly Button _rescanButton;
    private readonly Button _closeButton;
    private readonly CheckBox _windowsNativeCheckBox;
    private readonly CheckBox _playDaysOnlyCheckBox;
    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _contentPanel;
    private readonly Border _footerPanel;
    private readonly ViewportLazyLoader _lazyLoader;
    private readonly StackPanel _pendingSectionHost = new() { Spacing = 12 };
    private readonly StackPanel _ignoredSectionHost = new()
    {
        Spacing = 10,
        Visibility = Visibility.Collapsed
    };
    private readonly List<ClusterCardBinding> _clusterBindings = new();
    private readonly List<DuplicateCardBinding> _duplicateBindings = new();

    private Button? _selectAllButton;
    private Button? _recognizedOnlyButton;
    private Button? _restoreIgnoredButton;
    private Button? _returnToPendingButton;
    private Button? _duplicateCleanupButton;
    private Button? _startButton;
    private Button? _restoreAllIgnoredButton;
    private TextBlock? _executionStatusText;
    private ProgressBar? _executionProgressBar;
    private Button? _cancelButton;

    private HistoryScanPlan? _plan;
    private List<HostGameInfo> _games = new();
    private AlbumSettings _settings = new();
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _executeCts;
    private long _scanGeneration;
    private long _executionGeneration;
    private long _renderGeneration;
    private long _openSessionVersion;
    private BatchArchiveProgress? _lastProgress;
    private bool _isOpen;
    private bool _isScanning;
    private bool _isExecuting;
    private bool _isRestoring;
    private bool _hasCompleted;
    private bool _showingIgnoredView;
    private bool _ignoredHostDirty = true;
    private bool _forceRefreshOnClose;
    private bool _suppressFilterToggle;
    private string? _cleanupNotice;
    private string _cleanupNoticeTitle = "重复原图清理结果";
    private InfoBarSeverity _cleanupNoticeSeverity = InfoBarSeverity.Success;
    private string? _completionSummary;
    private IReadOnlyList<string>? _completionErrors;

    public HistoryOrganizerOverlay(
        Func<ContentDialog, Task<ContentDialogResult>> showDialog,
        Action<bool> closed,
        Action<InfoBarSeverity, string> log)
    {
        _showDialog = showDialog;
        _closed = closed;
        _log = log;

        Background = null;
        Padding = new Thickness(0);
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = true;

        _sourceSubtitle = new TextBlock
        {
            Text = "来源目录：正在读取…",
            FontSize = 12,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleText = AlbumTheme.Text("截图整理", 20, AlbumTheme.Primary, FontWeights.SemiBold);
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_sourceSubtitle);

        _rescanButton = AlbumTheme.ActionButton("重新扫描", "\uE72C");
        _rescanButton.Height = 32;
        _rescanButton.Click += OnRescanClick;
        _closeButton = AlbumTheme.ActionButton("返回", "\uE72B");
        _closeButton.Height = 32;
        _closeButton.Click += (_, _) => CloseAndNotify(_forceRefreshOnClose);
        _windowsNativeCheckBox = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "含其他截图",
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            },
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 1),
            IsChecked = false,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0)
        };
        ToolTipService.SetToolTip(
            _windowsNativeCheckBox,
            "除 Magpie 外，同时扫描目录内其他常见图片（如 Windows 原生、PixPin、Snipaste、ShareX 等）");
        _windowsNativeCheckBox.Checked += OnWindowsNativeScanToggle;
        _windowsNativeCheckBox.Unchecked += OnWindowsNativeScanToggle;

        _playDaysOnlyCheckBox = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "仅游玩日",
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            },
            Height = 32,
            MinWidth = 0,
            Padding = new Thickness(8, 0, 8, 1),
            IsChecked = true,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        ToolTipService.SetToolTip(
            _playDaysOnlyCheckBox,
            "勾选时仅显示当日有 PotatoVN 游玩记录的其他截图；取消勾选可显示全部日期并手动归属或忽略");
        _playDaysOnlyCheckBox.Checked += OnPlayDaysOnlyToggle;
        _playDaysOnlyCheckBox.Unchecked += OnPlayDaysOnlyToggle;
        SyncFilterCheckBoxesFromSettings();

        var headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerActions.Children.Add(_windowsNativeCheckBox);
        headerActions.Children.Add(_playDaysOnlyCheckBox);
        headerActions.Children.Add(_rescanButton);
        headerActions.Children.Add(_closeButton);

        var headerGrid = new Grid { ColumnSpacing = 16 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(headerActions, 1);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(headerActions);

        var headerHost = new Border
        {
            Background = null,
            Padding = new Thickness(20, 14, 16, 10),
            Child = headerGrid
        };

        _contentPanel = new StackPanel
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Spacing = 12,
            Padding = new Thickness(0, 14, 22, 20),
            Margin = new Thickness(20, 0, 0, 0)
        };
        _scrollViewer = new ScrollViewer
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _contentPanel
        };
        _lazyLoader = new ViewportLazyLoader(_scrollViewer);

        _footerPanel = new Border
        {
            Background = null,
            Padding = new Thickness(20, 8, 22, 14),
            Visibility = Visibility.Collapsed
        };

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(headerHost, 0);
        Grid.SetRow(_scrollViewer, 1);
        Grid.SetRow(_footerPanel, 2);
        Children.Add(headerHost);
        Children.Add(_scrollViewer);
        Children.Add(_footerPanel);
        ApplyTheme();
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public async Task OpenAsync()
    {
        if (IsOpen)
        {
            return;
        }

        _openSessionVersion++;
        _isOpen = true;
        _isRestoring = false;
        _showingIgnoredView = false;
        _forceRefreshOnClose = false;
        Visibility = Visibility.Visible;
        ApplyTheme();
        SyncFilterCheckBoxesFromSettings();
        _closeButton.Focus(FocusState.Programmatic);
        await ScanAsync(refreshGames: true);
    }

    public void RefreshTheme()
    {
        ApplyTheme();
        if (!_isOpen)
        {
            return;
        }

        _ignoredHostDirty = true;
        if (_isScanning && _plan is null && _contentPanel.Children.Count == 0)
        {
            RenderScanning();
        }
        else if (_plan is not null && !_isExecuting && !_hasCompleted)
        {
            RenderPlan(_plan, resetScroll: false);
        }
        else
        {
            if (_showingIgnoredView && _plan is not null)
            {
                EnsureIgnoredSectionBuilt();
            }

            if (_hasCompleted && _completionSummary is not null)
            {
                ShowCompletionFooter(_completionSummary, _completionErrors);
            }
            else
            {
                RefreshActiveFooterTheme();
            }
        }
    }

    public void CloseForUninstall(bool permanently = false)
    {
        CloseCore(refreshAlbum: false, notifyClosed: false);
        if (permanently)
        {
            _lazyLoader.Dispose();
        }
    }

    public void CloseFromKeyboard()
    {
        if (_isExecuting)
        {
            RequestExecutionCancel("正在取消…");
            return;
        }

        CloseAndNotify(_forceRefreshOnClose);
    }

    private void ApplyTheme()
    {
        _titleText.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        _sourceSubtitle.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);
        AlbumTheme.StyleSubtleButton(_rescanButton);
        AlbumTheme.StyleSubtleButton(_closeButton);
    }

    private void RefreshActiveFooterTheme()
    {
        if (_footerPanel.Child is Border card)
        {
            card.Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface);
            card.BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        }

        if (_executionStatusText is not null)
        {
            _executionStatusText.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        }

        if (_cancelButton is not null)
        {
            AlbumTheme.StyleSubtleButton(_cancelButton);
        }
    }

    private async Task ScanAsync(
        bool preserveNotice = false,
        bool silentRefresh = false,
        bool refreshGames = false,
        IReadOnlyList<HostGameInfo>? preloadedGames = null)
    {
        CancelScan();
        _renderGeneration++;
        _scanCts = new CancellationTokenSource();
        CancellationToken ct = _scanCts.Token;
        long generation = ++_scanGeneration;
        bool includeWindowsNative = _windowsNativeCheckBox.IsChecked == true;
        bool playDaysOnly = _playDaysOnlyCheckBox.IsChecked == true;
        _playDaysOnlyCheckBox.Visibility = includeWindowsNative ? Visibility.Visible : Visibility.Collapsed;

        bool keepExistingUi = silentRefresh || _plan is not null;
        if (!keepExistingUi)
        {
            _lazyLoader.Reset(CancellationToken.None);
            _clusterBindings.Clear();
            _duplicateBindings.Clear();
            _duplicateCleanupButton = null;
            _plan = null;
        }

        _isScanning = true;
        _isExecuting = false;
        _hasCompleted = false;
        _lastProgress = null;
        if (!preserveNotice)
        {
            _cleanupNotice = null;
        }

        _footerPanel.Visibility = Visibility.Collapsed;
        _footerPanel.Child = null;
        SetContentInteractionLocked(false);
        _rescanButton.IsEnabled = true;
        _closeButton.IsEnabled = true;

        try
        {
            _settings = Plugin.Store.LoadSettings();
        }
        catch
        {
            _settings = new AlbumSettings();
        }

        _sourceSubtitle.Text = $"来源目录：{ResolveSourceHint(_settings)}";
        UpdateSelectionToolbar();
        if (!keepExistingUi && _plan is null && _contentPanel.Children.Count == 0)
        {
            RenderScanning();
        }

        try
        {
            HistoryMatcherService matcher = Plugin.HistoryMatcher
                ?? throw new InvalidOperationException("截图整理服务尚未就绪");
            List<HostGameInfo> games;
            if (refreshGames)
            {
                _games = ExtractHostGames();
                games = _games;
            }
            else if (preloadedGames is { Count: > 0 })
            {
                games = preloadedGames.ToList();
            }
            else if (_games.Count > 0)
            {
                games = _games;
            }
            else
            {
                _games = ExtractHostGames();
                games = _games;
            }

            HistoryScanPlan plan = await matcher.ScanAsync(
                _settings,
                ct,
                includeWindowsNative,
                playDaysOnly,
                preloadedGames: games);
            if (!_isOpen || generation != _scanGeneration || ct.IsCancellationRequested)
            {
                return;
            }

            _plan = plan;
            _isScanning = false;
            _sourceSubtitle.Text = string.IsNullOrWhiteSpace(plan.SourceDirectory)
                ? "来源目录：未配置或目录不存在"
                : $"来源目录：{plan.SourceDirectory}";
            RenderPlan(plan, resetScroll: !silentRefresh);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isOpen || generation != _scanGeneration)
            {
                return;
            }

            _isScanning = false;
            _plan = null;
            _sourceSubtitle.Text = "来源目录：扫描失败";
            _windowsNativeCheckBox.IsEnabled = true;
            _playDaysOnlyCheckBox.IsEnabled = true;
            RenderError(ex.Message);
            _log(InfoBarSeverity.Warning, $"截图扫描失败: {ex.Message}");
        }
    }

    private static List<HostGameInfo> ExtractHostGames() =>
        Plugin.HostApi is { } hostApi
            ? Plugin.Catalog.Extract(hostApi)
            : new List<HostGameInfo>();

    private static string ResolveSourceHint(AlbumSettings settings)
    {
        try
        {
            string directory = Plugin.Store.ResolveWatchDirectory(settings);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return "未配置";
            }

            return Directory.Exists(directory) ? directory : $"{directory}（尚不存在）";
        }
        catch
        {
            return "无法解析监视目录";
        }
    }

    private void RenderScanning()
    {
        _renderGeneration++;
        _lazyLoader.Reset(CancellationToken.None);
        _clusterBindings.Clear();
        _duplicateBindings.Clear();
        _duplicateCleanupButton = null;
        _pendingSectionHost.Children.Clear();
        _ignoredSectionHost.Children.Clear();
        _ignoredHostDirty = true;
        _contentPanel.Children.Clear();
        var stack = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0)
        };
        stack.Children.Add(new ProgressRing
        {
            IsActive = true,
            Width = 38,
            Height = 38,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        TextBlock label = AlbumTheme.Text("正在扫描并比对游玩记录…", 14, AlbumTheme.Secondary);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(label);
        _contentPanel.Children.Add(new Grid
        {
            MinHeight = _scrollViewer.ViewportHeight > 240 ? _scrollViewer.ViewportHeight : 320,
            Children = { stack }
        });
        _scrollViewer.ChangeView(null, 0, null, true);
    }

    private void RenderError(string message)
    {
        _renderGeneration++;
        _lazyLoader.Reset(CancellationToken.None);
        _clusterBindings.Clear();
        _duplicateBindings.Clear();
        _duplicateCleanupButton = null;
        _pendingSectionHost.Children.Clear();
        _ignoredSectionHost.Children.Clear();
        _ignoredHostDirty = true;
        _contentPanel.Children.Clear();
        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 36, 16, 36)
        };
        stack.Children.Add(new FontIcon
        {
            Glyph = "\uE783",
            FontSize = 28,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        TextBlock title = AlbumTheme.Text("扫描失败", 18, AlbumTheme.Primary, FontWeights.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(title);
        TextBlock description = AlbumTheme.Text(message, 13, AlbumTheme.Secondary);
        description.HorizontalAlignment = HorizontalAlignment.Center;
        description.TextAlignment = TextAlignment.Center;
        description.MaxWidth = 520;
        stack.Children.Add(description);
        Button rescan = AlbumTheme.ActionButton("重新扫描", "\uE72C", accent: false, subtle: false);
        rescan.HorizontalAlignment = HorizontalAlignment.Center;
        rescan.Click += OnRescanClick;
        stack.Children.Add(rescan);
        _contentPanel.Children.Add(AlbumTheme.Card(stack, inner: false, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(20, 12, 20, 20)));
        _scrollViewer.ChangeView(null, 0, null, true);
    }

    private void RenderPlan(HistoryScanPlan plan, bool resetScroll)
    {
        double offset = resetScroll ? 0 : _scrollViewer.VerticalOffset;
        _lazyLoader.Reset(CancellationToken.None);
        _clusterBindings.Clear();
        _duplicateBindings.Clear();
        _duplicateCleanupButton = null;
        _pendingSectionHost.Children.Clear();
        _ignoredSectionHost.Children.Clear();
        _ignoredHostDirty = true;

        _contentPanel.Children.Clear();
        _selectAllButton = null;
        _recognizedOnlyButton = null;
        _restoreIgnoredButton = null;
        _returnToPendingButton = null;
        _startButton = null;
        _restoreAllIgnoredButton = null;

        _contentPanel.Children.Add(BuildKpiStrip(plan));
        if (!_isExecuting && !_hasCompleted)
        {
            _footerPanel.Child = BuildToolbar(plan);
            _footerPanel.Visibility = Visibility.Visible;
        }
        if (!string.IsNullOrWhiteSpace(_cleanupNotice))
        {
            _contentPanel.Children.Add(BuildCleanupNotice(
                _cleanupNoticeTitle,
                _cleanupNotice,
                _cleanupNoticeSeverity));
            _cleanupNotice = null;
            _cleanupNoticeTitle = "重复原图清理结果";
        }

        _contentPanel.Children.Add(_pendingSectionHost);
        _contentPanel.Children.Add(_ignoredSectionHost);
        PopulatePendingSection(plan);

        if (_showingIgnoredView)
        {
            EnsureIgnoredSectionBuilt();
        }

        UpdateOrganizerViewState();
        SetContentInteractionLocked(_isExecuting || _hasCompleted);
        _rescanButton.IsEnabled = !_isExecuting;
        _closeButton.IsEnabled = !_isExecuting;
        UpdateSelectionToolbar();
        if (resetScroll)
        {
            _scrollViewer.ChangeView(null, 0, null, true);
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_isOpen)
                {
                    _scrollViewer.ChangeView(null, 0, null, true);
                }
            });
        }
        else
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (_isOpen)
                {
                    _scrollViewer.ChangeView(null, offset, null, true);
                }
            });
        }

        _lazyLoader.Kick();
    }

    private void PopulatePendingSection(HistoryScanPlan plan)
    {
        const int batchSize = 6;
        long renderGen = ++_renderGeneration;
        _pendingSectionHost.Children.Clear();

        if (plan.DuplicateItems.Count > 0)
        {
            _pendingSectionHost.Children.Add(BuildDuplicateCleanupCard(plan, renderGen));
        }

        if (plan.Clusters.Count == 0)
        {
            _pendingSectionHost.Children.Add(BuildEmptyClusterCard(plan));
            return;
        }

        int nextIndex = 0;
        void AddNextBatch()
        {
            if (!_isOpen || renderGen != _renderGeneration)
            {
                return;
            }

            int batchEnd = Math.Min(nextIndex + batchSize, plan.Clusters.Count);
            for (; nextIndex < batchEnd; nextIndex++)
            {
                _pendingSectionHost.Children.Add(BuildClusterCard(plan.Clusters[nextIndex]));
            }

            _lazyLoader.Kick();
            if (nextIndex < plan.Clusters.Count)
            {
                DispatcherQueue?.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    AddNextBatch);
            }
        }

        AddNextBatch();
    }

    private void EnsureIgnoredSectionBuilt()
    {
        if (!_ignoredHostDirty || _plan is null)
        {
            return;
        }

        _ignoredSectionHost.Children.Clear();
        BuildIgnoredViewContent(_plan);
        _ignoredHostDirty = false;
    }

    private void ShowIgnoredView()
    {
        if (_plan is null || _isScanning || _isExecuting || _hasCompleted)
        {
            return;
        }

        _showingIgnoredView = true;
        EnsureIgnoredSectionBuilt();
        UpdateOrganizerViewState();
        _scrollViewer.ChangeView(null, 0, null, true);
        _lazyLoader.Kick();
    }

    private void ShowPendingView()
    {
        if (_isScanning || _isExecuting || _hasCompleted)
        {
            return;
        }

        _showingIgnoredView = false;
        UpdateOrganizerViewState();
        _scrollViewer.ChangeView(null, 0, null, true);
        _lazyLoader.Kick();
    }

    private FrameworkElement BuildKpiStrip(HistoryScanPlan plan)
    {
        int pending = plan.ExactCount + plan.HighCount + plan.MultiCandidateCount + plan.UnmatchedCount;
        int recognized = plan.ExactCount + plan.HighCount;
        int manual = plan.MultiCandidateCount + plan.UnmatchedCount;
        int skipped = plan.AlreadyIndexedCount + plan.IgnoredCount;
        int sourcePending = Math.Max(0, pending - plan.UnclassifiedArchivedCount);
        var grid = new ResponsiveGridPanel
        {
            MinColumns = 2,
            MaxColumns = 4,
            MinItemWidth = 170,
            ColumnSpacing = 10,
            RowSpacing = 10
        };
        string pendingDetail = plan.UnclassifiedArchivedCount > 0
            ? $"来源新图 {sourcePending} · 相册待归类 {plan.UnclassifiedArchivedCount}"
            : $"匹配文件 {plan.TotalMatchedFiles} 张";
        grid.Children.Add(BuildKpiCard("待整理", pending.ToString(), pendingDetail));
        grid.Children.Add(BuildKpiCard(
            "已自动识别",
            recognized.ToString(),
            $"精准 {plan.ExactCount} · 高置信 {plan.HighCount}"));
        grid.Children.Add(BuildKpiCard(
            "需手动确认",
            manual.ToString(),
            $"多作同日 {plan.MultiCandidateCount} · 无记录 {plan.UnmatchedCount}"));
        grid.Children.Add(BuildKpiCard(
            "重复 / 已忽略",
            skipped.ToString(),
            $"重复原图 {plan.AlreadyIndexedCount} · 已忽略 {plan.IgnoredCount}"));
        return grid;
    }

    private static Border BuildKpiCard(string title, string value, string detail)
    {
        StackPanel stack = AlbumTheme.Stack(
            3,
            AlbumTheme.Line(title, 12, AlbumTheme.Secondary),
            AlbumTheme.Text(value, 24, AlbumTheme.Primary, FontWeights.SemiBold),
            AlbumTheme.Line(detail, 11.5, AlbumTheme.Muted));
        Border card = AlbumTheme.Card(stack, inner: true, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(12, 10, 12, 10));
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        return card;
    }

    private FrameworkElement BuildToolbar(HistoryScanPlan plan)
    {
        _selectAllButton = AlbumTheme.ActionButton("全选");
        _selectAllButton.Width = 78;
        _selectAllButton.MinWidth = 78;
        _selectAllButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _selectAllButton.Click += (_, _) => SetSelectionForAll(!AreAllActiveItemsSelected());
        _recognizedOnlyButton = AlbumTheme.ActionButton("仅勾选已识别");
        _recognizedOnlyButton.Click += (_, _) => SelectRecognizedOnly();

        int totalIgnored = Math.Max(
            plan.IgnoredItems.Count,
            _settings.IgnoredHistorySha256Prefixes?.Count ?? 0);
        _restoreIgnoredButton = AlbumTheme.ActionButton($"已忽略 ({totalIgnored})", "\uE777");
        _restoreIgnoredButton.Click += (_, _) => ShowIgnoredView();
        _returnToPendingButton = AlbumTheme.ActionButton("返回待整理", "\uE72B");
        _returnToPendingButton.Click += (_, _) => ShowPendingView();

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        left.Children.Add(_selectAllButton);
        left.Children.Add(_recognizedOnlyButton);
        left.Children.Add(_restoreIgnoredButton);
        left.Children.Add(_returnToPendingButton);

        _startButton = AlbumTheme.ActionButton("归档已选 0 张", accent: false, subtle: false);
        _startButton.Height = 32;
        _startButton.Padding = new Thickness(14, 0, 14, 0);
        _startButton.VerticalContentAlignment = VerticalAlignment.Center;
        _startButton.Click += OnStartArchiveClick;
        _restoreAllIgnoredButton = AlbumTheme.ActionButton("全部恢复", accent: false, subtle: false);
        _restoreAllIgnoredButton.Height = 32;
        _restoreAllIgnoredButton.Padding = new Thickness(14, 0, 14, 0);
        _restoreAllIgnoredButton.VerticalContentAlignment = VerticalAlignment.Center;
        _restoreAllIgnoredButton.IsEnabled = totalIgnored > 0;
        ToolTipService.SetToolTip(_restoreAllIgnoredButton, "清空全部忽略记录并重新扫描");
        _restoreAllIgnoredButton.Click += async (_, _) => await RestoreAllIgnoredAsync();

        var rightAction = new Grid();
        rightAction.Children.Add(_startButton);
        rightAction.Children.Add(_restoreAllIgnoredButton);

        var toolbarGrid = new Grid { ColumnSpacing = 12 };
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(rightAction, 1);
        toolbarGrid.Children.Add(left);
        toolbarGrid.Children.Add(rightAction);

        UpdateOrganizerViewState();
        return AlbumTheme.Card(toolbarGrid, inner: true, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(12, 9, 12, 9));
    }

    private void UpdateOrganizerViewState()
    {
        int totalIgnored = _plan is null
            ? 0
            : Math.Max(
                _plan.IgnoredItems.Count,
                _settings.IgnoredHistorySha256Prefixes?.Count ?? 0);

        _pendingSectionHost.Visibility = _showingIgnoredView
            ? Visibility.Collapsed
            : Visibility.Visible;
        _ignoredSectionHost.Visibility = _showingIgnoredView
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_selectAllButton is not null)
        {
            _selectAllButton.Visibility = _showingIgnoredView
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (_recognizedOnlyButton is not null)
        {
            _recognizedOnlyButton.Visibility = _showingIgnoredView
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (_restoreIgnoredButton is not null)
        {
            _restoreIgnoredButton.Content = AlbumTheme.ButtonContent($"已忽略 ({totalIgnored})", "\uE777");
            _restoreIgnoredButton.Visibility = totalIgnored > 0 || _showingIgnoredView
                ? Visibility.Visible
                : Visibility.Collapsed;
            ToolTipService.SetToolTip(_restoreIgnoredButton, "查看已忽略的截图并选择性恢复");
            ApplyIgnoredFilterButtonStyle(_restoreIgnoredButton, _showingIgnoredView);
        }

        if (_returnToPendingButton is not null)
        {
            _returnToPendingButton.Visibility = _showingIgnoredView
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_startButton is not null)
        {
            _startButton.Visibility = _showingIgnoredView
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (_restoreAllIgnoredButton is not null)
        {
            _restoreAllIgnoredButton.Visibility = _showingIgnoredView
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private static FrameworkElement BuildCleanupNotice(
        string title,
        string message,
        InfoBarSeverity severity) => new InfoBar
    {
        IsOpen = true,
        IsClosable = true,
        Title = title,
        Message = message,
        Severity = severity
    };

    private FrameworkElement BuildDuplicateCleanupCard(HistoryScanPlan plan, long renderGen)
    {
        const int batchSize = 8;
        int count = plan.DuplicateItems.Count;
        var stack = new StackPanel { Spacing = 10 };
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(new FontIcon
        {
            Glyph = "\uE8B7",
            FontSize = 15,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary)
        });
        titleRow.Children.Add(AlbumTheme.Text(
            $"发现 {count} 张与相册完全重复的原图",
            15,
            AlbumTheme.Primary,
            FontWeights.SemiBold));
        titleRow.Children.Add(AlbumTheme.Badge("全量 SHA-256 已校验", AlbumBadgeTone.Green));
        stack.Children.Add(titleRow);
        stack.Children.Add(new TextBlock
        {
            Text = "原图位于归档目录之外，且文件大小与完整 SHA-256 均与相册副本一致。可逐项勾选要清理的原图，或点击缩略图 / 对比预览确认画面后再删除。",
            FontSize = 12,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
            TextWrapping = TextWrapping.Wrap
        });

        var rows = new StackPanel { Spacing = 8 };
        _duplicateCleanupButton = AlbumTheme.ActionButton(
            $"清理已选 {_duplicateBindings.Count} 张重复原图",
            "\uE74D",
            accent: false,
            subtle: false);
        _duplicateCleanupButton.HorizontalAlignment = HorizontalAlignment.Left;
        _duplicateCleanupButton.Click += async (_, _) => await OnCleanupDuplicatesClickAsync();

        int nextIndex = 0;
        void AppendDuplicateBatch()
        {
            if (!_isOpen || renderGen != _renderGeneration)
            {
                return;
            }

            int endIndex = Math.Min(nextIndex + batchSize, count);
            for (; nextIndex < endIndex; nextIndex++)
            {
                rows.Children.Add(BuildDuplicateRow(plan.DuplicateItems[nextIndex]));
            }

            _lazyLoader.Kick();
            UpdateSelectionToolbar();
            if (nextIndex < count)
            {
                DispatcherQueue?.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    AppendDuplicateBatch);
            }
        }

        AppendDuplicateBatch();
        stack.Children.Add(rows);
        stack.Children.Add(_duplicateCleanupButton);

        return AlbumTheme.Card(
            stack,
            inner: false,
            radius: AlbumTheme.CardCornerRadius,
            padding: new Thickness(14, 12, 14, 12));
    }

    private FrameworkElement BuildDuplicateRow(HistoryDuplicateItem item)
    {
        var checkBox = new CheckBox
        {
            IsChecked = true,
            IsThreeState = false,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(checkBox, "勾选后才会清理这张原图");
        checkBox.Checked += (_, _) => UpdateSelectionToolbar();
        checkBox.Unchecked += (_, _) => UpdateSelectionToolbar();
        _duplicateBindings.Add(new DuplicateCardBinding(item, checkBox));

        string? archivedPath = ScreenshotArchiveService.ResolveArchiveFilePath(
            _settings.ArchiveRoot,
            item.MatchedRelativePath);

        FrameworkElement sourceThumb = BuildDuplicateThumbnail(
            "原图",
            item.SourcePath,
            () => _ = ShowDuplicatePreviewAsync(item));
        FrameworkElement archiveThumb = BuildDuplicateThumbnail(
            "相册副本",
            archivedPath,
            () => _ = ShowDuplicatePreviewAsync(item));

        var arrow = new TextBlock
        {
            Text = "↔",
            FontSize = 15,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12)
        };

        var meta = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        meta.Children.Add(AlbumTheme.Line(item.FileName, 12.5, AlbumTheme.Primary, bold: true));
        meta.Children.Add(AlbumTheme.Line($"相册副本：{item.MatchedRelativePath}", 11, AlbumTheme.Secondary));
        meta.Children.Add(AlbumTheme.Line(
            $"{FormatExactBytes(item.FileSize)} · {FormatCapturedTime(item.CapturedAt)}",
            11,
            AlbumTheme.Muted));
        ToolTipService.SetToolTip(meta, $"{item.SourcePath}\n{item.MatchedRelativePath}");

        Button previewButton = AlbumTheme.ActionButton("对比预览");
        previewButton.VerticalAlignment = VerticalAlignment.Center;
        previewButton.Click += async (_, _) => await ShowDuplicatePreviewAsync(item);

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(checkBox, 0);
        Grid.SetColumn(sourceThumb, 1);
        Grid.SetColumn(arrow, 2);
        Grid.SetColumn(archiveThumb, 3);
        Grid.SetColumn(meta, 4);
        Grid.SetColumn(previewButton, 5);
        row.Children.Add(checkBox);
        row.Children.Add(sourceThumb);
        row.Children.Add(arrow);
        row.Children.Add(archiveThumb);
        row.Children.Add(meta);
        row.Children.Add(previewButton);

        return new Border
        {
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            Padding = new Thickness(10, 8, 10, 8),
            Child = row
        };
    }

    private FrameworkElement BuildDuplicateThumbnail(string labelText, string? path, Action onPreview)
    {
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Width = 80,
            Height = 45,
            Visibility = Visibility.Visible
        };
        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 16,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var layers = new Grid
        {
            Width = 80,
            Height = 45,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius)
        };
        layers.Children.Add(placeholder);
        layers.Children.Add(image);

        var frame = new Border
        {
            Width = 80,
            Height = 45,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Child = layers
        };
        var button = new Button
        {
            Content = frame,
            Width = 80,
            Height = 45,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AlbumTheme.BareButton(button, AlbumTheme.ControlCornerRadius);
        button.Click += (_, _) => onPreview();
        ToolTipService.SetToolTip(button, $"点击查看{labelText}对比预览");
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            _lazyLoader.Register(frame, image, placeholder, path, 160);
        }

        TextBlock label = AlbumTheme.Line(labelText, 11, AlbumTheme.Secondary);
        label.HorizontalAlignment = HorizontalAlignment.Left;
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(label);
        stack.Children.Add(button);
        return stack;
    }

    private async Task ShowDuplicatePreviewAsync(HistoryDuplicateItem item)
    {
        if (!_isOpen || _isScanning || _isExecuting)
        {
            return;
        }

        string? archivedPath = ScreenshotArchiveService.ResolveArchiveFilePath(
            _settings.ArchiveRoot,
            item.MatchedRelativePath);
        FileInfo? sourceInfo = TryGetFileInfo(item.SourcePath);
        FileInfo? archivedInfo = TryGetFileInfo(archivedPath);
        bool verified = false;
        string badgeText;
        AlbumBadgeTone badgeTone;

        if (sourceInfo is null || archivedInfo is null)
        {
            badgeText = "文件缺失，无法安全清理";
            badgeTone = AlbumBadgeTone.Amber;
        }
        else if (sourceInfo.Length != archivedInfo.Length)
        {
            badgeText = "文件大小不一致，请重新扫描";
            badgeTone = AlbumBadgeTone.Amber;
        }
        else
        {
            string sourceSha = string.Empty;
            string archivedSha = string.Empty;
            try
            {
                sourceSha = await ScreenshotArchiveService
                    .ComputeSha256HexAsync(item.SourcePath, CancellationToken.None);
                archivedSha = await ScreenshotArchiveService
                    .ComputeSha256HexAsync(archivedPath!, CancellationToken.None);
            }
            catch
            {
            }

            verified = IsFullSha256(sourceSha) &&
                       IsFullSha256(archivedSha) &&
                       string.Equals(sourceSha, archivedSha, StringComparison.OrdinalIgnoreCase);
            badgeText = verified ? "全量 SHA-256 逐字节一致" : "SHA-256 不一致，请重新扫描";
            badgeTone = verified ? AlbumBadgeTone.Green : AlbumBadgeTone.Amber;
        }

        if (!_isOpen)
        {
            return;
        }

        string sourceName = string.IsNullOrWhiteSpace(item.FileName)
            ? Path.GetFileName(item.SourcePath)
            : item.FileName;
        string archivedName = Path.GetFileName(item.MatchedRelativePath);
        if (string.IsNullOrWhiteSpace(archivedName))
        {
            archivedName = string.IsNullOrWhiteSpace(item.MatchedOriginalFileName)
                ? "相册副本"
                : item.MatchedOriginalFileName;
        }

        FrameworkElement sourcePane = BuildDuplicatePreviewPane(
            "原图",
            sourceName,
            item.SourcePath,
            FormatExactBytes(sourceInfo),
            FormatCapturedTime(sourceInfo, item.CapturedAt));
        FrameworkElement archivedPane = BuildDuplicatePreviewPane(
            "相册副本",
            archivedName,
            archivedPath,
            FormatExactBytes(archivedInfo),
            FormatCapturedTime(archivedInfo, default));

        var panes = new Grid { ColumnSpacing = 14 };
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(sourcePane, 0);
        Grid.SetColumn(archivedPane, 1);
        panes.Children.Add(sourcePane);
        panes.Children.Add(archivedPane);

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(AlbumTheme.Badge(badgeText, badgeTone));
        header.Children.Add(AlbumTheme.Line(
            verified ? "删除前仍会再次校验文件大小与完整哈希" : "清理按钮会自动跳过未通过校验的项目",
            11.5,
            AlbumTheme.Muted));

        var content = new StackPanel { Spacing = 12, Width = 496 };
        content.Children.Add(header);
        content.Children.Add(panes);

        var dialog = new ContentDialog
        {
            Title = "重复原图对比预览",
            Content = content,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.None
        };
        dialog.Resources["ContentDialogMaxWidth"] = 760d;
        await _showDialog(dialog);
    }

    private static FrameworkElement BuildDuplicatePreviewPane(
        string heading,
        string fileName,
        string? path,
        string sizeText,
        string capturedTimeText)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Visible
        };
        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 24,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var layers = new Grid
        {
            Height = 136,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius)
        };
        layers.Children.Add(placeholder);
        layers.Children.Add(image);
        var frame = new Border
        {
            Height = 136,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            Child = layers
        };

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            ToolTipService.SetToolTip(frame, path);
            _ = LoadDuplicatePreviewImageAsync(image, placeholder, path);
        }

        var nameBlock = AlbumTheme.Text(fileName, 12.5, AlbumTheme.Primary, FontWeights.SemiBold);
        nameBlock.TextWrapping = TextWrapping.NoWrap;
        nameBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(nameBlock, fileName);

        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(AlbumTheme.Line(heading, 12, AlbumTheme.Secondary, bold: true));
        stack.Children.Add(frame);
        stack.Children.Add(nameBlock);
        stack.Children.Add(AlbumTheme.Line($"精确大小：{sizeText}", 11.5, AlbumTheme.Secondary));
        stack.Children.Add(AlbumTheme.Line($"拍摄时间：{capturedTimeText}", 11.5, AlbumTheme.Secondary));
        return stack;
    }

    private static Task LoadDuplicatePreviewImageAsync(Image image, FontIcon placeholder, string path) =>
        LoadThumbnailIntoAsync(image, placeholder, path, 680, CancellationToken.None);

    private static async Task LoadThumbnailIntoAsync(
        Image image,
        FontIcon placeholder,
        string path,
        int decodePixelWidth,
        CancellationToken ct)
    {
        try
        {
            var bitmap = await ThumbnailLoader.LoadAsync(path, decodePixelWidth, ct);
            if (bitmap is null || ct.IsCancellationRequested)
            {
                return;
            }

            image.Source = bitmap;
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private List<HistoryDuplicateItem> GetSelectedDuplicates() =>
        _duplicateBindings
            .Where(static binding => binding.CheckBox.IsChecked == true)
            .Select(static binding => binding.Item)
            .ToList();

    private async Task OnCleanupDuplicatesClickAsync()
    {
        if (!_isOpen || _isScanning || _isExecuting || _plan is null || _plan.DuplicateItems.Count == 0)
        {
            return;
        }

        List<HistoryDuplicateItem> selectedDuplicates = GetSelectedDuplicates();
        int count = selectedDuplicates.Count;
        if (count == 0)
        {
            return;
        }

        var content = new TextBlock
        {
            Text = $"将先逐一校验文件大小与完整 SHA-256，再从原目录删除已选的 {count} 张重复源文件；相册中已归档的副本不受影响。",
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new ContentDialog
        {
            Title = "清理重复原图",
            Content = content,
            PrimaryButtonText = $"清理已选 {count} 张",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        long session = _openSessionVersion;
        ContentDialogResult result = await _showDialog(dialog);
        if (result != ContentDialogResult.Primary ||
            !_isOpen ||
            session != _openSessionVersion ||
            _isScanning ||
            _isExecuting ||
            _plan is null)
        {
            return;
        }

        await CleanupDuplicatesAsync(selectedDuplicates);
    }

    private async Task CleanupDuplicatesAsync(IReadOnlyList<HistoryDuplicateItem> duplicates)
    {
        if (_isScanning || _isExecuting || duplicates.Count == 0 || Plugin.HistoryMatcher is not { } matcher)
        {
            return;
        }

        CancelExecution();
        _executeCts = new CancellationTokenSource();
        CancellationToken ct = _executeCts.Token;
        long generation = ++_executionGeneration;
        _isExecuting = true;
        _hasCompleted = false;
        _forceRefreshOnClose = true;
        _lastProgress = null;

        SetContentInteractionLocked(true);
        _rescanButton.IsEnabled = false;
        _closeButton.IsEnabled = false;
        UpdateSelectionToolbar();
        ShowBusyFooter($"正在清理 {duplicates.Count} 张重复原图…");

        (int Deleted, int Failed, List<string> Errors) result = (0, 0, new List<string>());
        bool canceled = false;
        Exception? failure = null;
        try
        {
            result = await matcher.DeleteDuplicateSourceFilesAsync(duplicates, _settings, ct);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (!_isOpen || generation != _executionGeneration)
        {
            return;
        }

        _isExecuting = false;
        CancelExecution();

        string notice;
        InfoBarSeverity severity;
        if (canceled)
        {
            notice = result.Deleted > 0
                ? $"已取消清理，已删除 {result.Deleted} 张重复原图。"
                : "已取消清理重复原图。";
            severity = InfoBarSeverity.Warning;
        }
        else if (failure is not null)
        {
            notice = $"清理重复原图失败：{failure.Message}";
            severity = InfoBarSeverity.Error;
            _log(InfoBarSeverity.Warning, $"清理重复原图失败: {failure.Message}");
        }
        else if (result.Failed > 0)
        {
            string firstError = result.Errors.FirstOrDefault() ?? "部分文件无法删除";
            notice = $"已清理 {result.Deleted} 张重复原图，{result.Failed} 张跳过或失败（{firstError}）。";
            severity = InfoBarSeverity.Warning;
            _log(InfoBarSeverity.Warning, notice);
        }
        else
        {
            notice = $"已清理 {result.Deleted} 张重复原图，相册中已归档的副本保持不变。";
            severity = InfoBarSeverity.Success;
            _log(InfoBarSeverity.Success, notice);
        }

        _cleanupNoticeTitle = "重复原图清理结果";
        _cleanupNotice = notice;
        _cleanupNoticeSeverity = severity;
        await ScanAsync(preserveNotice: true, preloadedGames: _games);
    }

    private void ShowBusyFooter(string message)
    {
        _completionSummary = null;
        _completionErrors = null;
        _executionStatusText = new TextBlock
        {
            Text = message,
            FontSize = 13,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        };
        _executionProgressBar = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4
        };
        var left = new StackPanel { Spacing = 7 };
        left.Children.Add(_executionStatusText);
        left.Children.Add(_executionProgressBar);

        _cancelButton = AlbumTheme.ActionButton("取消");
        _cancelButton.Click += (_, _) => RequestExecutionCancel("正在取消清理…");

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(_cancelButton, 1);
        grid.Children.Add(left);
        grid.Children.Add(_cancelButton);

        _footerPanel.Child = AlbumTheme.Card(
            grid,
            inner: true,
            radius: AlbumTheme.CardCornerRadius,
            padding: new Thickness(12, 10, 12, 10));
        _footerPanel.Visibility = Visibility.Visible;
    }

    private Border BuildEmptyClusterCard(HistoryScanPlan plan)
    {
        int pending = plan.ExactCount + plan.HighCount + plan.MultiCandidateCount + plan.UnmatchedCount;
        string title;
        string description;
        if (plan.TotalMatchedFiles == 0)
        {
            if (string.IsNullOrWhiteSpace(plan.SourceDirectory) || !Directory.Exists(plan.SourceDirectory))
            {
                title = "未找到可扫描的截图目录";
                description = "请在设置中选择有效的 Magpie 监视目录，然后再回来重新扫描。";
            }
            else
            {
                title = "监视目录中没有匹配的截图";
                description = $"已检查：{plan.SourceDirectory}\n当前文件名匹配规则下没有找到待整理的截图。可以检查匹配规则或稍后重新扫描。";
            }
        }
        else if (pending == 0 && plan.AlreadyIndexedCount == 0)
        {
            title = "没有需要整理的截图";
            description = plan.IgnoredCount > 0
                ? $"已忽略 {plan.IgnoredCount} 张非游戏截图；可点击上方「已忽略」查看并选择性恢复。"
                : (_windowsNativeCheckBox.IsChecked == true && _playDaysOnlyCheckBox.IsChecked == true
                    ? "已按「仅游玩日」筛选，没有找到当日有游玩记录的其他截图。如需查看全部日期，请取消勾选「仅游玩日」。"
                    : "当前没有需要整理的截图。");
        }
        else if (pending == 0)
        {
            title = "这些截图都已经在相册中";
            description = plan.AlreadyIndexedCount > 0
                ? $"已自动跳过 {plan.AlreadyIndexedCount} 张已归档截图，无需重复整理。"
                : "当前没有需要整理的截图。";
        }
        else
        {
            title = "没有可展示的整理分组";
            description = "请重新扫描以刷新待整理截图。";
        }

        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 26, 16, 26)
        };
        stack.Children.Add(new FontIcon
        {
            Glyph = "\uE787",
            FontSize = 28,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        TextBlock titleBlock = AlbumTheme.Text(title, 18, AlbumTheme.Primary, FontWeights.SemiBold);
        titleBlock.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(titleBlock);
        TextBlock descriptionBlock = AlbumTheme.Text(description, 13, AlbumTheme.Secondary);
        descriptionBlock.HorizontalAlignment = HorizontalAlignment.Center;
        descriptionBlock.TextAlignment = TextAlignment.Center;
        descriptionBlock.MaxWidth = 560;
        stack.Children.Add(descriptionBlock);
        Button rescan = AlbumTheme.ActionButton("重新扫描", "\uE72C", accent: false, subtle: false);
        rescan.HorizontalAlignment = HorizontalAlignment.Center;
        rescan.Click += OnRescanClick;
        stack.Children.Add(rescan);
        return AlbumTheme.Card(stack, inner: false, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(20, 12, 20, 20));
    }

    private FrameworkElement BuildClusterCard(HistoryCluster cluster)
    {
        Guid? selectedUuid = ResolveClusterSelectedUuid(cluster);
        if (selectedUuid == Guid.Empty)
        {
            selectedUuid = null;
        }

        foreach (HistoryScreenshotItem item in cluster.Items)
        {
            item.SelectedGameUuid = selectedUuid;
        }

        bool allSelected = cluster.Items.Count > 0 && cluster.Items.All(static item => item.SelectedForArchive);
        bool suppressCheck = false;
        var candidateButtons = new List<(Button Button, Guid Uuid)>();

        var clusterCheck = new CheckBox
        {
            IsChecked = allSelected,
            IsThreeState = false,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0)
        };

        var dateLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        dateLine.Children.Add(new TextBlock
        {
            Text = FormatClusterRange(cluster),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
            VerticalAlignment = VerticalAlignment.Center
        });
        dateLine.Children.Add(AlbumTheme.Pill($"{cluster.Items.Count} 张"));
        dateLine.Children.Add(BuildConfidenceBadge(cluster));
        if (cluster.IsArchivedUnclassified)
        {
            dateLine.Children.Add(AlbumTheme.Badge("相册待归类", AlbumBadgeTone.Neutral));
        }

        var headerInfo = AlbumTheme.Stack(
            5,
            dateLine,
            AlbumTheme.Text(cluster.SummaryReason, 12, AlbumTheme.Secondary));
        Button clusterActionButton = AlbumTheme.ActionButton(
            cluster.IsArchivedUnclassified ? "移回原目录" : "忽略");
        clusterActionButton.Height = 28;
        clusterActionButton.MinHeight = 28;
        clusterActionButton.Padding = new Thickness(10, 0, 10, 1);
        clusterActionButton.VerticalAlignment = VerticalAlignment.Top;
        if (cluster.IsArchivedUnclassified)
        {
            ToolTipService.SetToolTip(clusterActionButton, "将此分组内的截图移回原截图目录（相册外）");
            clusterActionButton.Click += async (_, _) => await RestoreClusterToSourceAsync(cluster);
        }
        else
        {
            ToolTipService.SetToolTip(clusterActionButton, "忽略该分组内的非游戏截图，后续扫描不再提示");
            clusterActionButton.Click += (_, _) => IgnoreItems(cluster.Items);
        }

        var headerGrid = new Grid { ColumnSpacing = 8 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(clusterCheck, 0);
        Grid.SetColumn(headerInfo, 1);
        Grid.SetColumn(clusterActionButton, 2);
        headerGrid.Children.Add(clusterCheck);
        headerGrid.Children.Add(headerInfo);
        headerGrid.Children.Add(clusterActionButton);

        var thumbnailFlow = new FlowPanel
        {
            HorizontalSpacing = 8,
            VerticalSpacing = 8
        };
        int previewLimit = Math.Min(6, cluster.Items.Count);
        for (int i = 0; i < previewLimit; i++)
        {
            thumbnailFlow.Children.Add(BuildMiniThumbnail(cluster, i));
        }

        if (cluster.Items.Count > 6)
        {
            var overflowPill = new Border
            {
                Width = 56,
                Height = 68,
                CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
                Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
                BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"+{cluster.Items.Count - 6}",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var overflowButton = new Button
            {
                Content = overflowPill,
                Width = 56,
                Height = 68,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            AlbumTheme.BareButton(overflowButton, AlbumTheme.ControlCornerRadius);
            ToolTipService.SetToolTip(overflowButton, "点击预览其余截图");
            overflowButton.Click += async (_, _) => await ShowHistoryItemPreviewAsync(cluster, 6);
            thumbnailFlow.Children.Add(overflowButton);
        }

        var gameLabel = new TextBlock
        {
            Text = ResolveGameLabel(selectedUuid, cluster),
            FontSize = 13,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var attributionStack = new StackPanel { Spacing = 8 };
        if (cluster.DayCandidates.Count > 0)
        {
            var flow = new FlowPanel
            {
                HorizontalSpacing = 6,
                VerticalSpacing = 6
            };
            foreach (HistoryCandidate candidate in cluster.DayCandidates)
            {
                Button chip = AlbumTheme.SelectionPillButton($"{candidate.DisplayName} ({candidate.DailyMinutes}分钟)");
                Guid candidateUuid = candidate.GameUuid;
                chip.Click += (_, _) => ApplyClusterSelection(candidateUuid, updatePicker: true);
                candidateButtons.Add((chip, candidateUuid));
                flow.Children.Add(chip);
            }

            var candidateGrid = new Grid { ColumnSpacing = 8 };
            candidateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            candidateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var candidateLabel = AlbumTheme.Line("当日游玩：", 12, AlbumTheme.Secondary);
            candidateLabel.VerticalAlignment = VerticalAlignment.Top;
            candidateLabel.Margin = new Thickness(0, 5, 0, 0);
            Grid.SetColumn(candidateLabel, 0);
            Grid.SetColumn(flow, 1);
            candidateGrid.Children.Add(candidateLabel);
            candidateGrid.Children.Add(flow);
            attributionStack.Children.Add(candidateGrid);
        }

        var gameChevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 10,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
            VerticalAlignment = VerticalAlignment.Center
        };
        var pickerContent = new Grid { ColumnSpacing = 8 };
        pickerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(gameLabel, 0);
        Grid.SetColumn(gameChevron, 1);
        pickerContent.Children.Add(gameLabel);
        pickerContent.Children.Add(gameChevron);

        var gamePickerButton = new Button
        {
            Content = pickerContent,
            Height = 32,
            MinWidth = 220,
            MaxWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 0, 10, 1),
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius)
        };
        ApplyGamePickerButtonTheme(gamePickerButton);

        var attributionRow = new Grid { ColumnSpacing = 8 };
        attributionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        attributionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var attributionLabel = AlbumTheme.Line("归属到：", 12, AlbumTheme.Secondary);
        Grid.SetColumn(attributionLabel, 0);
        Grid.SetColumn(gamePickerButton, 1);
        attributionRow.Children.Add(attributionLabel);
        attributionRow.Children.Add(gamePickerButton);
        attributionStack.Children.Add(attributionRow);

        void UpdatePills(Guid? currentUuid)
        {
            foreach ((Button button, Guid uuid) in candidateButtons)
            {
                AlbumTheme.ApplySelectionPillStyle(button, currentUuid == uuid);
            }
        }

        void ApplyClusterSelection(Guid? uuid, bool updatePicker)
        {
            if (_isExecuting || _hasCompleted || !_isOpen)
            {
                return;
            }

            selectedUuid = uuid;
            foreach (HistoryScreenshotItem item in cluster.Items)
            {
                item.SelectedGameUuid = uuid;
                item.SelectedForArchive = true;
            }

            suppressCheck = true;
            clusterCheck.IsChecked = true;
            suppressCheck = false;

            UpdatePills(uuid);
            if (updatePicker)
            {
                gameLabel.Text = ResolveGameLabel(uuid, cluster);
            }

            UpdateSelectionToolbar();
        }

        gamePickerButton.Click += async (_, _) =>
        {
            if (_isExecuting || _hasCompleted || !_isOpen)
            {
                return;
            }

            GamePickResult? picked = await GamePickerDialog.ShowAsync(
                "选择归属游戏",
                _games,
                selectedUuid,
                allowUnclassified: true,
                _showDialog,
                allowAllGames: false);
            if (picked is null || !_isOpen || _isExecuting || _hasCompleted)
            {
                return;
            }

            Guid? pickedUuid = picked.IsUnclassified || picked.Uuid is null || picked.Uuid.Value == Guid.Empty
                ? null
                : picked.Uuid;
            ApplyClusterSelection(pickedUuid, updatePicker: true);
        };
        clusterCheck.Checked += (_, _) =>
        {
            if (suppressCheck)
            {
                return;
            }

            SetClusterArchiveSelection(cluster, true);
        };
        clusterCheck.Unchecked += (_, _) =>
        {
            if (suppressCheck)
            {
                return;
            }

            SetClusterArchiveSelection(cluster, false);
        };
        UpdatePills(selectedUuid);

        _clusterBindings.Add(new ClusterCardBinding(
            cluster,
            clusterCheck,
            checkedValue =>
            {
                suppressCheck = true;
                clusterCheck.IsChecked = checkedValue;
                suppressCheck = false;
            }));

        var cardContent = new StackPanel { Spacing = 10 };
        cardContent.Children.Add(headerGrid);
        cardContent.Children.Add(thumbnailFlow);
        cardContent.Children.Add(attributionStack);
        return AlbumTheme.Card(cardContent, inner: true, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(14, 12, 14, 12));
    }

    private FrameworkElement BuildMiniThumbnail(HistoryCluster cluster, int itemIndex)
    {
        HistoryScreenshotItem item = cluster.Items[itemIndex];
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Width = 120,
            Height = 68,
            Visibility = Visibility.Visible
        };
        var placeholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 18,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var layers = new Grid
        {
            Width = 120,
            Height = 68,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface)
        };
        layers.Children.Add(placeholder);
        layers.Children.Add(image);
        var border = new Border
        {
            Width = 120,
            Height = 68,
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Child = layers
        };
        var button = new Button
        {
            Content = border,
            Width = 120,
            Height = 68,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        AlbumTheme.BareButton(button, AlbumTheme.CardCornerRadius);
        button.Click += async (_, _) => await ShowHistoryItemPreviewAsync(cluster, itemIndex);
        ToolTipService.SetToolTip(button, $"{item.CapturedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}\n{item.FileName}\n点击查看大图预览");
        _lazyLoader.Register(button, image, placeholder, item.SourcePath, 240);
        return button;
    }

    private async Task ShowHistoryItemPreviewAsync(HistoryCluster cluster, int startIndex)
    {
        if (!_isOpen || _isScanning || _isExecuting || cluster.Items.Count == 0)
        {
            return;
        }

        int currentIndex = Math.Clamp(startIndex, 0, cluster.Items.Count - 1);
        CancellationTokenSource? loadCts = null;
        long loadGen = 0;

        void CancelLoad()
        {
            loadGen++;
            CancellationTokenSource? cts = loadCts;
            loadCts = null;
            if (cts is null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        var titleText = AlbumTheme.Text(string.Empty, 14, AlbumTheme.Primary, FontWeights.SemiBold);
        titleText.TextTrimming = TextTrimming.CharacterEllipsis;
        var metaText = AlbumTheme.Line(string.Empty, 12, AlbumTheme.Secondary);
        var counterText = AlbumTheme.Line(string.Empty, 12, AlbumTheme.Muted);
        counterText.HorizontalAlignment = HorizontalAlignment.Right;

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleStack = AlbumTheme.Stack(2, titleText, metaText);
        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(counterText, 1);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(counterText);

        var previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Visible
        };
        var previewPlaceholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 30,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var imageHost = new Grid
        {
            Height = 360,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface)
        };
        imageHost.Children.Add(previewPlaceholder);
        imageHost.Children.Add(previewImage);
        var imageFrame = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Child = imageHost
        };

        Button prevButton = AlbumTheme.ActionButton("上一张", "\uE76B");
        Button nextButton = AlbumTheme.ActionButton("下一张", "\uE76C");
        Button openExternalButton = AlbumTheme.ActionButton("打开原图", "\uE8A7");
        Button copyButton = AlbumTheme.ActionButton("复制图片", "\uE8C8");
        Button locateButton = AlbumTheme.ActionButton("打开所在位置", "\uE838");
        Button restoreToSourceButton = AlbumTheme.ActionButton("移回原目录", "\uE7A7");
        ToolTipService.SetToolTip(restoreToSourceButton, "把这张截图移回原截图目录（相册外）");
        Button ignoreOneButton = AlbumTheme.ActionButton("忽略此图");
        ToolTipService.SetToolTip(ignoreOneButton, "将该图加入忽略名单，后续扫描不再显示");

        var navPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        navPanel.Children.Add(prevButton);
        navPanel.Children.Add(nextButton);

        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actionPanel.Children.Add(openExternalButton);
        actionPanel.Children.Add(copyButton);
        actionPanel.Children.Add(locateButton);
        actionPanel.Children.Add(restoreToSourceButton);
        actionPanel.Children.Add(ignoreOneButton);

        var footerBar = new Grid { ColumnSpacing = 12 };
        footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(navPanel, 0);
        Grid.SetColumn(actionPanel, 1);
        footerBar.Children.Add(navPanel);
        footerBar.Children.Add(actionPanel);

        var content = new StackPanel { Spacing = 10, Width = 760 };
        content.Children.Add(headerGrid);
        content.Children.Add(imageFrame);
        content.Children.Add(footerBar);

        var dialog = new ContentDialog
        {
            Title = "截图预览",
            Content = content,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.None
        };
        dialog.Resources["ContentDialogMaxWidth"] = 920d;
        dialog.Closed += (_, _) => CancelLoad();

        async Task RenderCurrentAsync()
        {
            if (cluster.Items.Count == 0)
            {
                CancelLoad();
                dialog.Hide();
                return;
            }

            CancelLoad();
            var cts = new CancellationTokenSource();
            loadCts = cts;
            currentIndex = Math.Clamp(currentIndex, 0, cluster.Items.Count - 1);
            HistoryScreenshotItem current = cluster.Items[currentIndex];
            long gen = loadGen;
            titleText.Text = current.FileName;
            string reason = string.IsNullOrWhiteSpace(current.MatchReason) ? "无游玩记录" : current.MatchReason;
            metaText.Text = $"{FormatCapturedTime(current.CapturedAt)} · {FormatExactBytes(current.FileSize)} · {reason}";
            counterText.Text = cluster.Items.Count > 1 ? $"{currentIndex + 1} / {cluster.Items.Count}" : string.Empty;
            navPanel.Visibility = cluster.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            prevButton.IsEnabled = currentIndex > 0;
            nextButton.IsEnabled = currentIndex < cluster.Items.Count - 1;
            openExternalButton.IsEnabled = File.Exists(current.SourcePath);
            ignoreOneButton.Visibility = current.IsArchivedUnclassified
                ? Visibility.Collapsed
                : Visibility.Visible;
            restoreToSourceButton.Visibility = current.IsArchivedUnclassified
                ? Visibility.Visible
                : Visibility.Collapsed;
            restoreToSourceButton.IsEnabled = current.IsArchivedUnclassified &&
                                               !string.IsNullOrWhiteSpace(current.ExistingRecordId);

            previewImage.Source = null;
            previewPlaceholder.Visibility = Visibility.Visible;
            try
            {
                var bitmap = await ThumbnailLoader.LoadAsync(current.SourcePath, 960, cts.Token);
                if (gen != loadGen || cts.IsCancellationRequested || bitmap is null)
                {
                    return;
                }

                previewImage.Source = bitmap;
                previewPlaceholder.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        void NavigatePreview(int delta)
        {
            int nextIndex = currentIndex + delta;
            if (nextIndex < 0 || nextIndex >= cluster.Items.Count)
            {
                return;
            }

            currentIndex = nextIndex;
            _ = RenderCurrentAsync();
        }

        prevButton.Click += (_, _) => NavigatePreview(-1);
        nextButton.Click += (_, _) => NavigatePreview(1);
        dialog.KeyDown += (_, args) =>
        {
            if (cluster.Items.Count <= 1)
            {
                return;
            }

            if (args.Key == VirtualKey.Left)
            {
                args.Handled = true;
                NavigatePreview(-1);
            }
            else if (args.Key == VirtualKey.Right)
            {
                args.Handled = true;
                NavigatePreview(1);
            }
        };
        openExternalButton.Click += (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= cluster.Items.Count)
            {
                return;
            }

            string path = cluster.Items[currentIndex].SourcePath;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"打开原图失败: {ex.Message}");
            }
        };
        copyButton.Click += async (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= cluster.Items.Count)
            {
                return;
            }

            string path = cluster.Items[currentIndex].SourcePath;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                await LightboxOverlay.CopyImageFileToClipboardAsync(path);
                _log(InfoBarSeverity.Success, "已复制图片到剪贴板");
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"复制图片到剪贴板失败: {ex.Message}");
            }
        };
        locateButton.Click += (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= cluster.Items.Count)
            {
                return;
            }

            string path = cluster.Items[currentIndex].SourcePath;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"打开所在位置失败: {ex.Message}");
            }
        };
        ignoreOneButton.Click += (_, _) =>
        {
            if (currentIndex < 0 || currentIndex >= cluster.Items.Count)
            {
                return;
            }

            HistoryScreenshotItem target = cluster.Items[currentIndex];
            if (target.IsArchivedUnclassified)
            {
                return;
            }

            IgnoreItems(new[] { target });
            if (cluster.Items.Count == 0)
            {
                dialog.Hide();
                return;
            }

            if (currentIndex >= cluster.Items.Count)
            {
                currentIndex = cluster.Items.Count - 1;
            }

            _ = RenderCurrentAsync();
        };
        restoreToSourceButton.Click += async (_, _) =>
        {
            if (!_isOpen ||
                currentIndex < 0 ||
                currentIndex >= cluster.Items.Count ||
                _isScanning ||
                _isExecuting ||
                _isRestoring ||
                Plugin.Archive is not { } archive)
            {
                return;
            }

            HistoryScreenshotItem target = cluster.Items[currentIndex];
            if (!target.IsArchivedUnclassified || string.IsNullOrWhiteSpace(target.ExistingRecordId))
            {
                return;
            }

            long session = _openSessionVersion;
            _isRestoring = true;
            try
            {
                (bool restored, _, string? error) = await archive.RestoreRecordToSourceAsync(
                    target.ExistingRecordId,
                    _settings,
                    addToIgnoredHistory: true);
                if (!restored)
                {
                    _log(InfoBarSeverity.Warning, $"移回原目录失败: {error ?? "未知错误"}");
                    return;
                }

                if (!_isOpen || session != _openSessionVersion)
                {
                    return;
                }

                _forceRefreshOnClose = true;
                cluster.Items.Remove(target);
                if (cluster.Items.Count == 0)
                {
                    dialog.Hide();
                }
                else
                {
                    if (currentIndex >= cluster.Items.Count)
                    {
                        currentIndex = cluster.Items.Count - 1;
                    }

                    await RenderCurrentAsync();
                }

                if (!_isOpen || session != _openSessionVersion)
                {
                    return;
                }

                _cleanupNotice = "已移回原目录";
                _cleanupNoticeTitle = "移回原目录";
                _cleanupNoticeSeverity = InfoBarSeverity.Success;
                _ = ScanAsync(preserveNotice: true, silentRefresh: true, preloadedGames: _games);
            }
            finally
            {
                if (session == _openSessionVersion)
                {
                    _isRestoring = false;
                }
            }
        };

        _ = RenderCurrentAsync();
        try
        {
            await _showDialog(dialog);
        }
        finally
        {
            CancelLoad();
        }
    }

    private void IgnoreItems(IEnumerable<HistoryScreenshotItem> items)
    {
        if (_isScanning || _isExecuting || _hasCompleted || _plan is null)
        {
            return;
        }

        List<HistoryScreenshotItem> toIgnore = items
            .Where(static item =>
                item is not null &&
                !item.IsArchivedUnclassified &&
                !string.IsNullOrWhiteSpace(item.Sha256Prefix))
            .ToList();
        if (toIgnore.Count == 0)
        {
            return;
        }

        var removedSet = new HashSet<HistoryScreenshotItem>(toIgnore);
        List<string> keysToAdd = toIgnore
            .Select(static item => item.Sha256Prefix.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        try
        {
            _settings = Plugin.Store.UpdateSettings(latest =>
            {
                latest.IgnoredHistorySha256Prefixes ??= new List<string>();
                foreach (string key in keysToAdd)
                {
                    latest.IgnoredHistorySha256Prefixes.RemoveAll(prefix =>
                        string.Equals(prefix?.Trim(), key, StringComparison.OrdinalIgnoreCase));
                    latest.IgnoredHistorySha256Prefixes.Add(key);
                }
            });
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"保存忽略列表失败: {ex.Message}");
            return;
        }

        int removedCount = 0;
        for (int i = _plan.Clusters.Count - 1; i >= 0; i--)
        {
            HistoryCluster cluster = _plan.Clusters[i];
            int before = cluster.Items.Count;
            cluster.Items.RemoveAll(removedSet.Contains);
            int delta = before - cluster.Items.Count;
            if (delta > 0)
            {
                removedCount += delta;
                if (cluster.Items.Count == 0)
                {
                    _plan.Clusters.RemoveAt(i);
                }
            }
        }

        if (removedCount > 0)
        {
            _plan.IgnoredCount += removedCount;
            foreach (HistoryScreenshotItem item in removedSet)
            {
                item.SelectedForArchive = false;
                if (!_plan.IgnoredItems.Contains(item))
                {
                    _plan.IgnoredItems.Add(item);
                }
            }

            var ignoredOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (_settings.IgnoredHistorySha256Prefixes is { Count: > 0 } ignoredPrefixes)
            {
                for (int i = 0; i < ignoredPrefixes.Count; i++)
                {
                    string? rawKey = ignoredPrefixes[i];
                    if (!string.IsNullOrWhiteSpace(rawKey))
                    {
                        ignoredOrder[rawKey.Trim()] = i;
                    }
                }
            }

            _plan.IgnoredItems = _plan.IgnoredItems
                .OrderByDescending(item =>
                    !string.IsNullOrWhiteSpace(item.Sha256Prefix) &&
                    ignoredOrder.TryGetValue(item.Sha256Prefix.Trim(), out int order)
                        ? order
                        : -1)
                .ThenByDescending(static item => item.CapturedAt)
                .ToList();
            RecountPlanConfidences(_plan);
            RenderPlan(_plan, resetScroll: false);
        }
    }

    private async Task RestoreClusterToSourceAsync(HistoryCluster cluster)
    {
        if (!_isOpen || _isScanning || _isExecuting || _isRestoring || _hasCompleted || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<HistoryScreenshotItem> targets = cluster.Items
            .Where(static item =>
                item.IsArchivedUnclassified &&
                !string.IsNullOrWhiteSpace(item.ExistingRecordId))
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        long session = _openSessionVersion;
        _isRestoring = true;
        try
        {
            int restoredCount = 0;
            string? firstError = null;
            foreach (HistoryScreenshotItem target in targets)
            {
                if (!_isOpen || session != _openSessionVersion)
                {
                    return;
                }

                (bool restored, _, string? error) = await archive.RestoreRecordToSourceAsync(
                    target.ExistingRecordId!,
                    _settings,
                    addToIgnoredHistory: true);
                if (restored)
                {
                    restoredCount++;
                }
                else
                {
                    firstError ??= error ?? "未知错误";
                }
            }

            if (restoredCount == 0)
            {
                _log(InfoBarSeverity.Warning, $"移回原目录失败: {firstError ?? "未知错误"}");
                return;
            }

            if (!_isOpen || session != _openSessionVersion)
            {
                return;
            }

            _forceRefreshOnClose = true;
            _cleanupNotice = restoredCount == targets.Count
                ? $"已移回原目录 {restoredCount} 张"
                : $"已移回原目录 {restoredCount} 张，{targets.Count - restoredCount} 张失败";
            _cleanupNoticeTitle = "移回原目录";
            _cleanupNoticeSeverity = restoredCount == targets.Count
                ? InfoBarSeverity.Success
                : InfoBarSeverity.Warning;
            if (!string.IsNullOrWhiteSpace(firstError))
            {
                _log(InfoBarSeverity.Warning, $"移回原目录部分失败: {firstError}");
            }

            await ScanAsync(preserveNotice: true, silentRefresh: true, preloadedGames: _games);
        }
        finally
        {
            if (session == _openSessionVersion)
            {
                _isRestoring = false;
            }
        }
    }

    private void BuildIgnoredViewContent(HistoryScanPlan plan)
    {
        int settingsCount = _settings.IgnoredHistorySha256Prefixes?.Count ?? 0;
        int hiddenCount = Math.Max(0, settingsCount - plan.IgnoredItems.Count);
        void AppendHiddenNotice()
        {
            if (hiddenCount <= 0)
            {
                return;
            }

            var note = new Border
            {
                Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
                BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
                Padding = new Thickness(12, 10, 12, 10),
                Child = AlbumTheme.Text(
                    $"另有 {hiddenCount} 条来自其他筛选条件（如未勾选“含其他截图”）或已移出目录的忽略记录，点击右上角「全部恢复」可清空全部忽略记录。",
                    12,
                    AlbumTheme.Muted)
            };
            _ignoredSectionHost.Children.Add(note);
        }

        if (plan.IgnoredItems.Count == 0)
        {
            var emptyStack = new StackPanel
            {
                Spacing = 7,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(12, 18, 12, 18)
            };
            emptyStack.Children.Add(new FontIcon
            {
                Glyph = "\uE777",
                FontSize = 24,
                Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            TextBlock emptyText = AlbumTheme.Text(
                "当前扫描范围内没有可显示的已忽略截图",
                13.5,
                AlbumTheme.Secondary,
                FontWeights.SemiBold);
            emptyText.HorizontalAlignment = HorizontalAlignment.Center;
            emptyStack.Children.Add(emptyText);
            _ignoredSectionHost.Children.Add(AlbumTheme.Card(
                emptyStack,
                inner: true,
                radius: AlbumTheme.CardCornerRadius,
                padding: new Thickness(16, 10, 16, 10)));
            AppendHiddenNotice();
        }
        else
        {
            const int batchSize = 8;
            long renderGen = _renderGeneration;
            int nextIndex = 0;

            void AppendIgnoredBatch()
            {
                if (!_isOpen || renderGen != _renderGeneration)
                {
                    return;
                }

                int endIndex = Math.Min(nextIndex + batchSize, plan.IgnoredItems.Count);
                for (; nextIndex < endIndex; nextIndex++)
                {
                    _ignoredSectionHost.Children.Add(BuildIgnoredItemCard(plan.IgnoredItems[nextIndex]));
                }

                _lazyLoader.Kick();
                if (nextIndex < plan.IgnoredItems.Count)
                {
                    DispatcherQueue?.TryEnqueue(
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                        AppendIgnoredBatch);
                    return;
                }

                AppendHiddenNotice();
            }

            AppendIgnoredBatch();
        }
    }

    private FrameworkElement BuildIgnoredItemCard(HistoryScreenshotItem item)
    {
        var thumbImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Width = 120,
            Height = 68,
            Visibility = Visibility.Visible
        };
        var thumbPlaceholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 18,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var thumbLayers = new Grid
        {
            Width = 120,
            Height = 68,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Layer),
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius)
        };
        thumbLayers.Children.Add(thumbPlaceholder);
        thumbLayers.Children.Add(thumbImage);
        var thumbFrame = new Border
        {
            Width = 120,
            Height = 68,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Child = thumbLayers
        };
        var thumbButton = new Button
        {
            Content = thumbFrame,
            Width = 120,
            Height = 68,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        AlbumTheme.BareButton(thumbButton, AlbumTheme.ControlCornerRadius);
        ToolTipService.SetToolTip(thumbButton, $"{item.FileName}\n点击查看大图预览");
        thumbButton.Click += async (_, _) => await ShowIgnoredItemPreviewAsync(item);
        _lazyLoader.Register(thumbButton, thumbImage, thumbPlaceholder, item.SourcePath, 240);

        TextBlock nameText = AlbumTheme.Line(item.FileName, 13, AlbumTheme.Primary, bold: true);
        ToolTipService.SetToolTip(nameText, item.FileName);
        TextBlock metaText = AlbumTheme.Line(
            $"{FormatCapturedTime(item.CapturedAt)} · {FormatExactBytes(item.FileSize)}",
            11.5,
            AlbumTheme.Muted);
        var metaStack = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaStack.Children.Add(nameText);
        metaStack.Children.Add(metaText);
        ToolTipService.SetToolTip(metaStack, item.SourcePath);

        Button restoreButton = AlbumTheme.ActionButton("恢复");
        restoreButton.VerticalAlignment = VerticalAlignment.Center;
        restoreButton.Click += async (_, _) =>
        {
            if (TryRestoreIgnoredItem(item))
            {
                await ScanAsync(preserveNotice: true, silentRefresh: true, preloadedGames: _games);
            }
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(thumbButton, 0);
        Grid.SetColumn(metaStack, 1);
        Grid.SetColumn(restoreButton, 2);
        grid.Children.Add(thumbButton);
        grid.Children.Add(metaStack);
        grid.Children.Add(restoreButton);

        return new Border
        {
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            Padding = new Thickness(10, 8, 10, 8),
            Child = grid
        };
    }

    private async Task ShowIgnoredItemPreviewAsync(HistoryScreenshotItem item)
    {
        if (!_isOpen || _isScanning || _isExecuting || _plan is null || !_plan.IgnoredItems.Contains(item))
        {
            return;
        }

        using var loadCts = new CancellationTokenSource();
        TextBlock titleText = AlbumTheme.Line(item.FileName, 14, AlbumTheme.Primary, bold: true);
        TextBlock metaText = AlbumTheme.Line(
            $"{FormatCapturedTime(item.CapturedAt)} · {FormatExactBytes(item.FileSize)}",
            12,
            AlbumTheme.Muted);

        var previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Visible
        };
        var previewPlaceholder = new FontIcon
        {
            Glyph = "\uEB9F",
            FontSize = 30,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var imageHost = new Grid
        {
            Height = 340,
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface)
        };
        imageHost.Children.Add(previewPlaceholder);
        imageHost.Children.Add(previewImage);
        var imageFrame = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Child = imageHost
        };

        Button openOriginalButton = AlbumTheme.ActionButton("打开原图", "\uE8A7");
        openOriginalButton.IsEnabled = File.Exists(item.SourcePath);
        Button copyButton = AlbumTheme.ActionButton("复制图片", "\uE8C8");
        Button locateButton = AlbumTheme.ActionButton("打开所在位置", "\uE838");
        Button restoreButton = AlbumTheme.ActionButton("恢复此图");
        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        actionPanel.Children.Add(openOriginalButton);
        actionPanel.Children.Add(copyButton);
        actionPanel.Children.Add(locateButton);
        actionPanel.Children.Add(restoreButton);

        var content = new StackPanel { Spacing = 10, Width = 640 };
        content.Children.Add(titleText);
        content.Children.Add(metaText);
        content.Children.Add(imageFrame);
        content.Children.Add(actionPanel);

        var dialog = new ContentDialog
        {
            Title = "已忽略的截图",
            Content = content,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.None
        };
        dialog.Resources["ContentDialogMaxWidth"] = 760d;

        openOriginalButton.Click += (_, _) =>
        {
            if (!File.Exists(item.SourcePath))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = item.SourcePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"打开原图失败: {ex.Message}");
            }
        };
        copyButton.Click += async (_, _) =>
        {
            if (!File.Exists(item.SourcePath))
            {
                return;
            }

            try
            {
                await LightboxOverlay.CopyImageFileToClipboardAsync(item.SourcePath);
                _log(InfoBarSeverity.Success, "已复制图片到剪贴板");
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"复制图片到剪贴板失败: {ex.Message}");
            }
        };
        locateButton.Click += (_, _) =>
        {
            if (!File.Exists(item.SourcePath))
            {
                return;
            }

            try
            {
                Process.Start("explorer.exe", $"/select,\"{item.SourcePath}\"");
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"打开所在位置失败: {ex.Message}");
            }
        };
        restoreButton.Click += async (_, _) =>
        {
            if (!TryRestoreIgnoredItem(item))
            {
                return;
            }

            dialog.Hide();
            await ScanAsync(preserveNotice: true, silentRefresh: true, preloadedGames: _games);
        };

        _ = LoadThumbnailIntoAsync(
            previewImage,
            previewPlaceholder,
            item.SourcePath,
            960,
            loadCts.Token);
        try
        {
            await _showDialog(dialog);
        }
        finally
        {
            loadCts.Cancel();
        }
    }

    private bool TryRestoreIgnoredItem(HistoryScreenshotItem item)
    {
        if (!_isOpen || _isScanning || _isExecuting || _plan is null)
        {
            return false;
        }

        string target = item.Sha256Prefix?.Trim() ?? string.Empty;
        if (target.Length == 0)
        {
            return false;
        }

        try
        {
            _settings = Plugin.Store.UpdateSettings(latest =>
            {
                latest.IgnoredHistorySha256Prefixes ??= new List<string>();
                latest.IgnoredHistorySha256Prefixes.RemoveAll(prefix =>
                    string.Equals(prefix?.Trim(), target, StringComparison.OrdinalIgnoreCase));
            });
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"恢复忽略列表失败: {ex.Message}");
            return false;
        }

        _plan.IgnoredItems.Remove(item);
        _plan.IgnoredCount = Math.Max(0, _plan.IgnoredCount - 1);
        if ((_settings.IgnoredHistorySha256Prefixes?.Count ?? 0) == 0)
        {
            _showingIgnoredView = false;
        }

        return true;
    }

    private async Task RestoreAllIgnoredAsync()
    {
        if (!_isOpen || _isScanning || _isExecuting || _isRestoring || _plan is null)
        {
            return;
        }

        int totalIgnored = Math.Max(
            _plan.IgnoredItems.Count,
            _settings.IgnoredHistorySha256Prefixes?.Count ?? 0);
        if (totalIgnored == 0)
        {
            return;
        }

        var content = new TextBlock
        {
            Text = $"确定清空全部 {totalIgnored} 条忽略记录并重新扫描吗？这些截图将重新出现在待整理列表中。",
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new ContentDialog
        {
            Title = "全部恢复已忽略截图",
            Content = content,
            PrimaryButtonText = "全部恢复",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        long session = _openSessionVersion;
        ContentDialogResult result = await _showDialog(dialog);
        if (result != ContentDialogResult.Primary ||
            !_isOpen ||
            session != _openSessionVersion ||
            _isScanning ||
            _isExecuting ||
            _isRestoring ||
            _plan is null)
        {
            return;
        }

        try
        {
            _settings = Plugin.Store.UpdateSettings(latest =>
            {
                latest.IgnoredHistorySha256Prefixes = new List<string>();
            });
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"恢复忽略列表失败: {ex.Message}");
            return;
        }

        if (!_isOpen || session != _openSessionVersion)
        {
            return;
        }

        _plan.IgnoredItems.Clear();
        _plan.IgnoredCount = 0;
        _showingIgnoredView = false;
        await ScanAsync(preserveNotice: true, silentRefresh: true, preloadedGames: _games);
    }

    private static void RecountPlanConfidences(HistoryScanPlan plan)
    {
        plan.ExactCount = 0;
        plan.HighCount = 0;
        plan.MultiCandidateCount = 0;
        plan.UnmatchedCount = 0;
        foreach (HistoryScreenshotItem item in plan.Clusters.SelectMany(static c => c.Items))
        {
            switch (item.Confidence)
            {
                case MatchConfidence.Exact:
                    plan.ExactCount++;
                    break;
                case MatchConfidence.High:
                    plan.HighCount++;
                    break;
                case MatchConfidence.MultiCandidate:
                    plan.MultiCandidateCount++;
                    break;
                default:
                    plan.UnmatchedCount++;
                    break;
            }
        }
    }

    private static void ApplyGamePickerButtonTheme(Button button)
    {
        AlbumTheme.StyleSubtleButton(button);
        Brush background = AlbumTheme.GetBrush(null, AlbumTheme.Subtle);
        Brush border = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        Brush foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        button.Background = background;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.Foreground = foreground;
        AlbumTheme.SetResourceBrush(button, "ButtonBackground", background);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrush", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPointerOver", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPressed", border);
        AlbumTheme.SetResourceBrush(button, "ButtonForeground", foreground);
    }

    private static void ApplyIgnoredFilterButtonStyle(Button button, bool active)
    {
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Brush background = active ? AlbumTheme.GetBrush(null, AlbumTheme.ControlFill) : transparent;
        Brush hoverBackground = active
            ? AlbumTheme.GetBrush(null, AlbumTheme.CardBackground)
            : AlbumTheme.GetBrush(null, AlbumTheme.ControlFill);
        Brush pressedBackground = AlbumTheme.GetBrush(null, AlbumTheme.Layer);
        Brush border = active ? AlbumTheme.GetBrush(null, AlbumTheme.Stroke) : transparent;
        Brush foreground = AlbumTheme.GetBrush(null, active ? AlbumTheme.Primary : AlbumTheme.Secondary);
        Brush hoverForeground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);

        button.Background = background;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.Foreground = foreground;
        AlbumTheme.SetResourceBrush(button, "ButtonBackground", background);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPointerOver", hoverBackground);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPressed", pressedBackground);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundDisabled", background);
        AlbumTheme.SetResourceBrush(button, "ButtonForeground", foreground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPointerOver", hoverForeground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPressed", hoverForeground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundDisabled", AlbumTheme.GetBrush(null, AlbumTheme.Muted));
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrush", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPointerOver", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPressed", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushDisabled", border);

        if (button.Content is StackPanel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (child is FontIcon icon)
                {
                    icon.Foreground = active
                        ? AlbumTheme.GetBrush(null, AlbumTheme.Accent)
                        : foreground;
                }
                else if (child is TextBlock text)
                {
                    text.Foreground = foreground;
                    text.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                }
            }
        }
    }

    private string ResolveGameLabel(Guid? uuid, HistoryCluster cluster)
    {
        if (uuid is null || uuid == Guid.Empty)
        {
            return cluster.IsArchivedUnclassified
                ? "待选择游戏（保留在未归类）"
                : "未归类（放入未归类文件夹）";
        }

        HostGameInfo? game = _games.FirstOrDefault(candidate => candidate is not null && candidate.Uuid == uuid.Value);
        if (game is not null && !string.IsNullOrWhiteSpace(game.DisplayName))
        {
            return game.DisplayName;
        }

        if (cluster.SuggestedGameUuid == uuid && !string.IsNullOrWhiteSpace(cluster.SuggestedGameName))
        {
            return cluster.SuggestedGameName!;
        }

        HistoryCandidate? candidate = cluster.DayCandidates.FirstOrDefault(candidate => candidate.GameUuid == uuid.Value);
        if (candidate is not null && !string.IsNullOrWhiteSpace(candidate.DisplayName))
        {
            return candidate.DisplayName;
        }

        HistoryScreenshotItem? item = cluster.Items.FirstOrDefault(item =>
            item.SuggestedGameUuid == uuid && !string.IsNullOrWhiteSpace(item.SuggestedGameName));
        if (item?.SuggestedGameName is { Length: > 0 } name)
        {
            return name;
        }

        return "未知作品";
    }

    private static Guid? ResolveClusterSelectedUuid(HistoryCluster cluster)
    {
        if (cluster.Items.Count == 0)
        {
            return cluster.SuggestedGameUuid;
        }

        Guid? first = cluster.Items[0].SelectedGameUuid;
        return cluster.Items.All(item => item.SelectedGameUuid == first)
            ? first
            : cluster.SuggestedGameUuid;
    }

    private static string FormatClusterRange(HistoryCluster cluster)
    {
        DateTimeOffset start = cluster.StartTime.ToLocalTime();
        DateTimeOffset end = cluster.EndTime.ToLocalTime();
        return start.Date == end.Date
            ? $"{start:yyyy-MM-dd}  {start:HH:mm} – {end:HH:mm}"
            : $"{start:yyyy-MM-dd HH:mm} – {end:yyyy-MM-dd HH:mm}";
    }

    private static Border BuildConfidenceBadge(HistoryCluster cluster)
    {
        if (cluster.OverallConfidence == MatchConfidence.High &&
            cluster.Items.Count > 0 &&
            cluster.Items.All(static item => string.Equals(
                item.AttributionSource,
                AttributionSources.FileNameMatch,
                StringComparison.OrdinalIgnoreCase)))
        {
            return AlbumTheme.Badge("文件名匹配", AlbumBadgeTone.Accent);
        }

        return cluster.OverallConfidence switch
        {
            MatchConfidence.Exact => AlbumTheme.Badge("精准时段", AlbumBadgeTone.Green),
            MatchConfidence.High => AlbumTheme.Badge("单日唯一", AlbumBadgeTone.Accent),
            MatchConfidence.MultiCandidate => AlbumTheme.Badge("多作候选", AlbumBadgeTone.Amber),
            _ => AlbumTheme.Badge("无游玩记录", AlbumBadgeTone.Muted)
        };
    }

    private void SetClusterArchiveSelection(HistoryCluster cluster, bool selected)
    {
        if (_isExecuting || _hasCompleted)
        {
            return;
        }

        foreach (HistoryScreenshotItem item in cluster.Items)
        {
            item.SelectedForArchive = selected;
        }

        UpdateSelectionToolbar();
    }

    private void SetSelectionForAll(bool selected)
    {
        if (_plan is null || _isExecuting || _hasCompleted)
        {
            return;
        }

        foreach (HistoryScreenshotItem item in _plan.Clusters.SelectMany(static cluster => cluster.Items))
        {
            item.SelectedForArchive = selected;
        }

        foreach (ClusterCardBinding binding in _clusterBindings)
        {
            binding.SetCheckedSilently(selected);
        }

        UpdateSelectionToolbar();
    }

    private void SelectRecognizedOnly()
    {
        if (_plan is null || _isExecuting || _hasCompleted)
        {
            return;
        }

        foreach (HistoryScreenshotItem item in _plan.Clusters.SelectMany(static cluster => cluster.Items))
        {
            item.SelectedForArchive = item.Confidence is MatchConfidence.Exact or MatchConfidence.High;
        }

        foreach (ClusterCardBinding binding in _clusterBindings)
        {
            bool allSelected = binding.Cluster.Items.Count > 0 &&
                               binding.Cluster.Items.All(static item => item.SelectedForArchive);
            binding.SetCheckedSilently(allSelected);
        }

        UpdateSelectionToolbar();
    }

    private List<HistoryScreenshotItem> GetSelectedItems()
    {
        if (_plan is null)
        {
            return new List<HistoryScreenshotItem>();
        }

        return _plan.Clusters
            .SelectMany(static cluster => cluster.Items)
            .Where(static item => item.SelectedForArchive && !item.AlreadyIndexed)
            .ToList();
    }

    private void UpdateSelectionToolbar()
    {
        List<HistoryScreenshotItem> selectedItems = GetSelectedItems();
        int count = selectedItems.Count;
        bool interactive = !_isExecuting && !_hasCompleted;
        _windowsNativeCheckBox.IsEnabled = interactive;
        _playDaysOnlyCheckBox.IsEnabled = interactive && _windowsNativeCheckBox.IsChecked == true;
        if (_restoreIgnoredButton is not null)
        {
            _restoreIgnoredButton.IsEnabled = interactive && !_isScanning;
        }
        int duplicateCount = GetSelectedDuplicates().Count;
        foreach (DuplicateCardBinding binding in _duplicateBindings)
        {
            binding.CheckBox.IsEnabled = interactive;
        }

        if (_duplicateCleanupButton is not null)
        {
            _duplicateCleanupButton.Content = AlbumTheme.ButtonContent(
                $"清理已选 {duplicateCount} 张重复原图",
                "\uE74D");
            _duplicateCleanupButton.IsEnabled = interactive && !_isScanning && duplicateCount > 0;
        }

        if (_startButton is not null)
        {
            _startButton.Content = AlbumTheme.ButtonContent(ResolveStartButtonLabel(selectedItems));
            _startButton.IsEnabled = interactive && !_isScanning && count > 0;
        }

        if (_selectAllButton is not null)
        {
            bool allSelected = AreAllActiveItemsSelected();
            _selectAllButton.Content = AlbumTheme.ButtonContent(allSelected ? "取消全选" : "全选");
            _selectAllButton.IsEnabled = interactive && !_showingIgnoredView;
        }

        if (_recognizedOnlyButton is not null)
        {
            _recognizedOnlyButton.IsEnabled = interactive && !_showingIgnoredView;
        }

        int totalIgnored = _plan is null
            ? 0
            : Math.Max(
                _plan.IgnoredItems.Count,
                _settings.IgnoredHistorySha256Prefixes?.Count ?? 0);
        if (_restoreAllIgnoredButton is not null)
        {
            _restoreAllIgnoredButton.IsEnabled = interactive && !_isScanning && totalIgnored > 0;
        }
    }

    private bool AreAllActiveItemsSelected()
    {
        if (_plan is null)
        {
            return false;
        }

        List<HistoryScreenshotItem> items = _plan.Clusters
            .SelectMany(static cluster => cluster.Items)
            .ToList();
        return items.Count > 0 && items.All(static item => item.SelectedForArchive);
    }

    private static string ResolveStartButtonLabel(IReadOnlyList<HistoryScreenshotItem> selectedItems)
    {
        int count = selectedItems.Count;
        if (count == 0)
        {
            return "归档已选 0 张";
        }

        bool hasArchived = selectedItems.Any(static item => item.IsArchivedUnclassified);
        bool hasSource = selectedItems.Any(static item => !item.IsArchivedUnclassified);
        if (hasArchived && hasSource)
        {
            return $"处理已选 {count} 张";
        }

        return hasArchived
            ? $"归类已选 {count} 张"
            : $"归档已选 {count} 张";
    }

    private void OnRescanClick(object sender, RoutedEventArgs e)
    {
        if (_isExecuting)
        {
            return;
        }

        _ = ScanAsync(refreshGames: true);
    }

    private void SyncFilterCheckBoxesFromSettings()
    {
        bool includeOther = false;
        bool playDaysOnly = true;
        try
        {
            AlbumSettings settings = Plugin.Store.LoadSettings();
            includeOther = settings.HistoryIncludeOtherScreenshots;
            playDaysOnly = settings.HistoryPlayDaysOnly;
        }
        catch
        {
        }

        _suppressFilterToggle = true;
        try
        {
            _windowsNativeCheckBox.IsChecked = includeOther;
            _playDaysOnlyCheckBox.IsChecked = playDaysOnly;
            _playDaysOnlyCheckBox.Visibility = includeOther ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _suppressFilterToggle = false;
        }
    }

    private void PersistFilterPreferences()
    {
        bool includeOther = _windowsNativeCheckBox.IsChecked == true;
        bool playDaysOnly = _playDaysOnlyCheckBox.IsChecked == true;
        try
        {
            _settings = Plugin.Store.UpdateSettings(s =>
            {
                s.HistoryIncludeOtherScreenshots = includeOther;
                s.HistoryPlayDaysOnly = playDaysOnly;
            });
        }
        catch
        {
        }
    }

    private void OnWindowsNativeScanToggle(object sender, RoutedEventArgs e)
    {
        _playDaysOnlyCheckBox.Visibility = _windowsNativeCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_suppressFilterToggle)
        {
            return;
        }

        PersistFilterPreferences();
        if (!_isOpen || _isExecuting || _hasCompleted)
        {
            return;
        }

        _ = ScanAsync(silentRefresh: true, preloadedGames: _games);
    }

    private void OnPlayDaysOnlyToggle(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterToggle)
        {
            return;
        }

        PersistFilterPreferences();
        if (!_isOpen || _isExecuting || _hasCompleted || _windowsNativeCheckBox.IsChecked != true)
        {
            return;
        }

        _ = ScanAsync(silentRefresh: true, preloadedGames: _games);
    }

    private async void OnStartArchiveClick(object sender, RoutedEventArgs e)
    {
        if (_isExecuting || _isScanning || _hasCompleted || _plan is null || Plugin.HistoryMatcher is not { } matcher)
        {
            return;
        }

        List<HistoryScreenshotItem> selectedItems = GetSelectedItems();
        if (selectedItems.Count == 0)
        {
            return;
        }

        CancelExecution();
        _executeCts = new CancellationTokenSource();
        CancellationToken ct = _executeCts.Token;
        long generation = ++_executionGeneration;
        _isExecuting = true;
        _hasCompleted = false;
        _forceRefreshOnClose = true;
        _lastProgress = null;

        SetContentInteractionLocked(true);
        _rescanButton.IsEnabled = false;
        _closeButton.IsEnabled = false;
        UpdateSelectionToolbar();
        ShowExecutionFooter(selectedItems.Count);

        var progress = new Progress<BatchArchiveProgress>(update =>
        {
            if (!_isOpen || generation != _executionGeneration || !_isExecuting)
            {
                return;
            }

            _lastProgress = update;
            if (_executionStatusText is not null)
            {
                _executionStatusText.Text = $"正在归档 {update.Processed} / {update.Total}：{update.CurrentFileName}";
            }

            if (_executionProgressBar is not null)
            {
                _executionProgressBar.Value = update.Total > 0
                    ? Math.Clamp(100d * update.Processed / update.Total, 0, 100)
                    : 0;
            }
        });

        BatchArchiveResult? result = null;
        bool canceled = false;
        try
        {
            result = await matcher.ExecutePlanAsync(selectedItems, _settings, progress, ct);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            result = new BatchArchiveResult
            {
                TotalRequested = selectedItems.Count,
                Failed = selectedItems.Count,
                Errors = new List<string> { ex.Message }
            };
            _log(InfoBarSeverity.Warning, $"批量归档截图失败: {ex.Message}");
        }

        if (!_isOpen || generation != _executionGeneration)
        {
            return;
        }

        _isExecuting = false;
        _hasCompleted = true;
        UpdateSelectionToolbar();
        SetContentInteractionLocked(true);
        _rescanButton.IsEnabled = true;
        _closeButton.IsEnabled = true;

        if (canceled)
        {
            int succeeded = _lastProgress?.Succeeded ?? 0;
            int skipped = _lastProgress?.Skipped ?? 0;
            int failed = _lastProgress?.Failed ?? 0;
            ShowCompletionFooter($"已取消 · 成功 {succeeded} 张 · 跳过 {skipped} 张 · 失败 {failed} 张", null);
        }
        else
        {
            BatchArchiveResult completed = result ?? new BatchArchiveResult { TotalRequested = selectedItems.Count };
            ShowCompletionFooter(
                $"成功 {completed.Succeeded} 张 · 跳过 {completed.Skipped} 张 · 失败 {completed.Failed} 张",
                completed.Errors);
        }
    }

    private void ShowExecutionFooter(int total)
    {
        _completionSummary = null;
        _completionErrors = null;
        _executionStatusText = new TextBlock
        {
            Text = $"正在归档 0 / {total}：准备中…",
            FontSize = 13,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        };
        _executionProgressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 4
        };
        var left = new StackPanel { Spacing = 7 };
        left.Children.Add(_executionStatusText);
        left.Children.Add(_executionProgressBar);

        _cancelButton = AlbumTheme.ActionButton("取消归档");
        _cancelButton.Click += (_, _) => RequestExecutionCancel("正在取消归档…");

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(_cancelButton, 1);
        grid.Children.Add(left);
        grid.Children.Add(_cancelButton);
        _footerPanel.Child = AlbumTheme.Card(grid, inner: true, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(12, 10, 12, 10));
        _footerPanel.Visibility = Visibility.Visible;
    }

    private void ShowCompletionFooter(string summary, IReadOnlyList<string>? errors)
    {
        _completionSummary = summary;
        _completionErrors = errors;
        var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(AlbumTheme.Text(summary, 14, AlbumTheme.Primary, FontWeights.SemiBold));
        if (errors is { Count: > 0 })
        {
            string firstError = errors[0];
            TextBlock errorLine = AlbumTheme.Line(
                errors.Count > 1 ? $"错误详情：{firstError}（共 {errors.Count} 条）" : $"错误详情：{firstError}",
                11.5,
                AlbumTheme.Muted);
            ToolTipService.SetToolTip(errorLine, string.Join("\n", errors.Take(12)));
            left.Children.Add(errorLine);
        }

        Button continueButton = AlbumTheme.ActionButton("继续整理", "\uE72C");
        continueButton.Click += (_, _) => _ = ScanAsync(refreshGames: false);

        Button returnButton = AlbumTheme.ActionButton("完成并返回相册", accent: false, subtle: false);
        returnButton.Click += (_, _) => CloseAndNotify(true);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(continueButton);
        actions.Children.Add(returnButton);

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(left);
        grid.Children.Add(actions);
        _footerPanel.Child = AlbumTheme.Card(grid, inner: true, radius: AlbumTheme.CardCornerRadius, padding: new Thickness(12, 10, 12, 10));
        _footerPanel.Visibility = Visibility.Visible;
        _executionStatusText = null;
        _executionProgressBar = null;
        _cancelButton = null;
    }

    private void SetContentInteractionLocked(bool locked)
    {
        _contentPanel.IsHitTestVisible = !locked;
        _contentPanel.Opacity = locked ? 0.65 : 1.0;
    }

    private void RequestExecutionCancel(string statusText)
    {
        if (!_isExecuting)
        {
            return;
        }

        if (_cancelButton is not null)
        {
            _cancelButton.IsEnabled = false;
        }

        if (_executionStatusText is not null)
        {
            _executionStatusText.Text = statusText;
        }

        CancelExecution(invalidate: false);
    }

    private void CloseAndNotify(bool refreshAlbum) => CloseCore(refreshAlbum, notifyClosed: true);

    private void CloseCore(bool refreshAlbum, bool notifyClosed)
    {
        if (!IsOpen)
        {
            return;
        }

        _openSessionVersion++;
        CancelScan();
        CancelExecution();
        _renderGeneration++;
        _lazyLoader.Reset(CancellationToken.None);
        _clusterBindings.Clear();
        _duplicateBindings.Clear();
        _duplicateCleanupButton = null;
        _pendingSectionHost.Children.Clear();
        _ignoredSectionHost.Children.Clear();
        _ignoredHostDirty = true;
        _isOpen = false;
        _isScanning = false;
        _isExecuting = false;
        _isRestoring = false;
        _hasCompleted = false;
        _showingIgnoredView = false;
        _plan = null;
        _cleanupNotice = null;
        _cleanupNoticeTitle = "重复原图清理结果";
        _completionSummary = null;
        _completionErrors = null;
        Visibility = Visibility.Collapsed;
        SetContentInteractionLocked(false);
        _contentPanel.Children.Clear();
        _footerPanel.Child = null;
        _footerPanel.Visibility = Visibility.Collapsed;
        _startButton = null;
        _selectAllButton = null;
        _recognizedOnlyButton = null;
        _restoreIgnoredButton = null;
        _returnToPendingButton = null;
        _restoreAllIgnoredButton = null;
        _executionStatusText = null;
        _executionProgressBar = null;
        _cancelButton = null;
        if (notifyClosed)
        {
            _closed(refreshAlbum);
        }
    }

    private void CancelScan()
    {
        _scanGeneration++;
        if (_scanCts is null)
        {
            return;
        }

        try
        {
            _scanCts.Cancel();
            _scanCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _scanCts = null;
        }
    }

    private void CancelExecution(bool invalidate = true)
    {
        if (invalidate)
        {
            _executionGeneration++;
        }

        if (_executeCts is null)
        {
            return;
        }

        try
        {
            _executeCts.Cancel();
            _executeCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _executeCts = null;
        }
    }

    private static FileInfo? TryGetFileInfo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatExactBytes(long bytes) =>
        $"{bytes.ToString("N0", CultureInfo.InvariantCulture)} 字节";

    private static string FormatExactBytes(FileInfo? info) =>
        info is null ? "—" : FormatExactBytes(info.Length);

    private static string FormatCapturedTime(DateTimeOffset capturedAt) =>
        capturedAt == default
            ? "—"
            : capturedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string FormatCapturedTime(FileInfo? info, DateTimeOffset fallback)
    {
        if (info is null)
        {
            return FormatCapturedTime(fallback);
        }

        try
        {
            return ScreenshotArchiveService
                .ResolveCapturedAt(info)
                .LocalDateTime
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return FormatCapturedTime(fallback);
        }
    }

    private static bool IsFullSha256(string? value) =>
        value is { Length: 64 } && value.All(static character => Uri.IsHexDigit(character));

    private sealed record ClusterCardBinding(
        HistoryCluster Cluster,
        CheckBox CheckBox,
        Action<bool> SetCheckedSilently);

    private sealed record DuplicateCardBinding(
        HistoryDuplicateItem Item,
        CheckBox CheckBox);
}
