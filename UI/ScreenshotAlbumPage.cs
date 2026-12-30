using System.Diagnostics;
using GalgameManager.Models;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Contracts.NavigationApi;
using GalgameManager.WinApp.Base.Contracts.NavigationApi.NavigateParameters;
using GalgameManager.WinApp.Base.Models;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Services;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace PotatoVN.ScreenshotAlbum.UI;

public sealed class ScreenshotAlbumPage : Page
{
    private static readonly HashSet<ScreenshotAlbumPage> ActivePages = new();
    private static readonly List<WeakReference<ScreenshotAlbumPage>> AllInstances = new();
    private static readonly object ActivePagesLock = new();
    private static readonly SolidColorBrush WhiteBrush = new(Color.FromArgb(255, 255, 255, 255));
    private static readonly SolidColorBrush GoldBrush = new(Color.FromArgb(255, 251, 191, 36));
    private static readonly SolidColorBrush TileLetterboxBrush = new(Microsoft.UI.Colors.Black);
    private static readonly SolidColorBrush SelectionUncheckedBrush = new(Color.FromArgb(64, 0, 0, 0));
    private static readonly RadialGradientBrush FavoriteStarHaloBrush = CreateFavoriteStarHaloBrush();
    private static readonly Windows.Foundation.Point[] FavoriteStarPoints =
    [
        new(9.00, 2.00),
        new(10.82, 6.49),
        new(15.66, 6.84),
        new(11.95, 9.96),
        new(13.11, 14.66),
        new(9.00, 12.10),
        new(4.89, 14.66),
        new(6.05, 9.96),
        new(2.34, 6.84),
        new(7.18, 6.49)
    ];

    // Preserved across sidebar tab switches so navigating away and back never resets filter/scroll or stutters.
    private static string _persistedActiveView = "grid";
    private static string? _persistedSelectedGameKey;
    private static string _persistedMediaFilter = "all";
    private static string _persistedSearchText = string.Empty;
    private static double _persistedScrollOffset;
    private static AlbumSettings? _cachedSettings;
    private static List<ScreenshotRecord>? _cachedRecords;
    private static List<HostGameInfo>? _cachedGames;
    private static Dictionary<Guid, HostGameInfo>? _cachedGamesByUuid;
    private static long _cachedIndexWriteTicks;
    private static bool _cacheValid;
    private static long _lastMissingCheckUtcTicks;
    private static long _lastMissingCheckIndexTicks;
    private static bool _lastMissingArchiveRootMissing;
    private static List<string>? _lastMissingIdsSnapshot;

    private readonly Grid _root;
    private readonly Grid _header;
    private readonly Grid _headerLayout;
    private readonly StackPanel _headerLeft;
    private readonly StackPanel _headerActions;
    private readonly Button _gridViewButton;
    private readonly Button _gamesViewButton;
    private readonly Button _gameFilterButton;
    private readonly Flyout _gameFilterFlyout;
    private readonly TextBlock _gameFilterText;
    private readonly FontIcon _gameFilterChevron;
    private readonly StackPanel _gameActionsPanel;
    private readonly Border _gameActionsDivider;
    private readonly Button _openGameFolderButton;
    private readonly Button _openGameDetailButton;
    private readonly Button _mediaFilterButton;
    private readonly TextBlock _mediaFilterText;
    private readonly FontIcon _mediaFilterChevron;
    private readonly ToggleMenuFlyoutItem _mediaAllItem;
    private readonly ToggleMenuFlyoutItem _mediaFavoritesItem;
    private readonly ToggleMenuFlyoutItem _mediaUnclassifiedItem;
    private readonly Button _searchToggleButton;
    private readonly Grid _searchHost;
    private readonly TextBox _searchBox;
    private readonly Button _searchClearButton;
    private readonly Button _selectButton;
    private readonly Button _historyButton;
    private readonly Border _selectionCountHost;
    private readonly TextBlock _selectionCountText;
    private readonly Button _selectAllButton;
    private readonly Button _batchAssignButton;
    private readonly Button _batchFavoriteButton;
    private readonly Button _batchDeleteButton;
    private readonly Button _doneSelectingButton;
    private readonly ScrollViewer _scrollViewer;
    private readonly StackPanel _contentPanel;
    private readonly Border _missingFilesBanner;
    private readonly FontIcon _missingBannerIcon;
    private readonly TextBlock _missingBannerTitle;
    private readonly TextBlock _missingBannerMessage;
    private readonly Button _locateMissingButton;
    private readonly Button _pruneMissingButton;
    private readonly Button _dismissMissingBannerButton;
    private readonly StackPanel _gridViewHost;
    private readonly StackPanel _gamesViewHost;
    private readonly Border _pageStatusToast;
    private readonly TextBlock _pageStatusText;
    private readonly Button _pageStatusActionButton;
    private readonly ViewportLazyLoader _gridLazyLoader;
    private readonly ViewportLazyLoader _gamesLazyLoader;
    private LightboxOverlay? _lightbox;
    private HistoryOrganizerOverlay? _historyOverlay;

    private readonly List<TileRef> _tileRefs = new();
    private List<GridScrollAnchor>? _preLightboxAnchors;
    private readonly HashSet<string> _selectedRecordIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingRecordIds = new(StringComparer.Ordinal);
    private List<ScreenshotRecord> _records = new();
    private List<HostGameInfo> _games = new();
    private Dictionary<Guid, HostGameInfo> _gamesByUuid = new();
    private List<ScreenshotRecord> _visibleGridRecords = new();
    private AlbumSettings _settings = new();

    private FrameworkElement? _windowRootElement;
    private CancellationTokenSource? _gridViewCts;
    private CancellationTokenSource? _gamesViewCts;
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _missingCheckCts;
    private CancellationTokenSource? _pageStatusCts;
    private Action? _pageStatusAction;
    private bool _pageStatusIsError;
    private bool _onlyMissingFilter;
    private int _dismissedMissingCount = -1;
    private bool _dismissedArchiveRootMissing;
    private string _activeView = "grid";
    private string? _selectedGameKey;
    private string _mediaFilter = "all";
    private string _searchText = string.Empty;
    private Storyboard? _searchStoryboard;
    private long _renderVersion;
    private long _gridRenderVersion;
    private long _gamesRenderVersion;
    private bool _gridDirty = true;
    private bool _gamesDirty = true;
    private bool _gridBatchIncomplete;
    private bool _gamesBatchIncomplete;
    private double _gridScrollOffset;
    private double _gamesScrollOffset;
    private double? _pendingInitialScrollOffset;
    private bool _multiSelectMode;
    private bool _isBatchBusy;
    private bool _isPageLoaded;
    private bool _hasLoadedOnce;
    private bool _disposed;
    private bool _dialogOpen;
    private bool _isGameFilterFlyoutOpen;
    private bool _refreshPending;
    private bool _updatingToolbar;
    private bool _suppressSearchChange;
    private bool _searchExpanded;
    private bool _toolbarThemeApplied;
    private ElementTheme _lastAppliedTheme = ElementTheme.Default;

    public ScreenshotAlbumPage()
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
        lock (ActivePagesLock)
        {
            AllInstances.Add(new WeakReference<ScreenshotAlbumPage>(this));
        }

        Background = null;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        _root = new Grid { Background = null };
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _headerLayout = new Grid { ColumnSpacing = 10 };
        _headerLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _headerLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _headerLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _gridViewButton = CreateViewModeButton("\uE80A", "截图网格");
        _gridViewButton.Click += (_, _) => SwitchToView("grid");
        _gamesViewButton = CreateViewModeButton("\uE8FD", "按游戏分组");
        _gamesViewButton.Click += (_, _) => SwitchToView("games");
        var viewTogglePair = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        viewTogglePair.Children.Add(_gridViewButton);
        viewTogglePair.Children.Add(_gamesViewButton);

        _gameFilterText = new TextBlock
        {
            Text = "全部游戏",
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gameFilterChevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        var gameFilterContent = new Grid { ColumnSpacing = 6 };
        gameFilterContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        gameFilterContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_gameFilterText, 0);
        Grid.SetColumn(_gameFilterChevron, 1);
        gameFilterContent.Children.Add(_gameFilterText);
        gameFilterContent.Children.Add(_gameFilterChevron);
        _gameFilterFlyout = GamePickerDialog.CreateFilterFlyout(
            () => BuildFilterPickerGames(BuildGameFilterOptions()),
            () => TryGetSelectedGameUuid(out Guid currentUuid) ? currentUuid : null,
            ResolveCurrentTheme,
            OnGameFilterPicked,
            open => _isGameFilterFlyoutOpen = open);
        _gameFilterButton = new Button
        {
            Content = gameFilterContent,
            Height = 32,
            MaxWidth = 220,
            Padding = new Thickness(10, 0, 9, 1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Flyout = _gameFilterFlyout
        };
        ToolTipService.SetToolTip(_gameFilterButton, "筛选游戏（按最后运行时间排序）");

        _openGameFolderButton = AlbumTheme.IconButton("\uE838", "打开所在文件夹");
        _openGameFolderButton.Click += (_, _) => OpenSelectedGameFolder();
        _openGameDetailButton = AlbumTheme.IconButton("\uE8A7", "打开 PVN 游戏详情");
        _openGameDetailButton.Click += (_, _) =>
        {
            if (ResolveSelectedHostGame() is { } game)
            {
                OpenGameDetail(game.Uuid);
            }
        };
        _gameActionsDivider = new Border
        {
            Width = 1,
            Height = 18,
            Margin = new Thickness(0, 0, 4, 0),
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            VerticalAlignment = VerticalAlignment.Center
        };
        _gameActionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _gameActionsPanel.Children.Add(_gameActionsDivider);
        _gameActionsPanel.Children.Add(_openGameFolderButton);
        _gameActionsPanel.Children.Add(_openGameDetailButton);

        _mediaAllItem = new ToggleMenuFlyoutItem { Text = "全部截图", Tag = "all", IsChecked = true };
        _mediaFavoritesItem = new ToggleMenuFlyoutItem { Text = "已收藏", Tag = "favorites" };
        _mediaUnclassifiedItem = new ToggleMenuFlyoutItem { Text = "待归类", Tag = "unclassified" };
        _mediaAllItem.Click += OnMediaFilterItemClick;
        _mediaFavoritesItem.Click += OnMediaFilterItemClick;
        _mediaUnclassifiedItem.Click += OnMediaFilterItemClick;
        var mediaFilterFlyout = new MenuFlyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft
        };
        mediaFilterFlyout.Items.Add(_mediaAllItem);
        mediaFilterFlyout.Items.Add(_mediaFavoritesItem);
        mediaFilterFlyout.Items.Add(_mediaUnclassifiedItem);
        _mediaFilterText = new TextBlock
        {
            Text = "全部截图",
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        _mediaFilterChevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        var mediaFilterContent = new Grid { ColumnSpacing = 6 };
        mediaFilterContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mediaFilterContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_mediaFilterText, 0);
        Grid.SetColumn(_mediaFilterChevron, 1);
        mediaFilterContent.Children.Add(_mediaFilterText);
        mediaFilterContent.Children.Add(_mediaFilterChevron);
        _mediaFilterButton = new Button
        {
            Content = mediaFilterContent,
            MaxWidth = 152,
            Height = 32,
            Padding = new Thickness(10, 0, 9, 1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Flyout = mediaFilterFlyout
        };

        _headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        _headerLeft.Children.Add(viewTogglePair);
        _headerLeft.Children.Add(_gameFilterButton);
        _headerLeft.Children.Add(_mediaFilterButton);
        _headerLeft.Children.Add(_gameActionsPanel);

        _searchToggleButton = AlbumTheme.ActionButton("搜索", "\uE721");
        _searchToggleButton.Height = 32;
        ToolTipService.SetToolTip(_searchToggleButton, "搜索截图（Ctrl+F）");
        _searchToggleButton.Click += (_, _) => ExpandSearch(animate: true);

        _searchBox = new TextBox
        {
            PlaceholderText = string.Empty,
            Height = 32,
            FontSize = 13,
            Padding = new Thickness(10, 5, 30, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        _searchBox.TextChanged += OnSearchTextChanged;
        _searchBox.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Escape)
            {
                return;
            }

            args.Handled = true;
            CollapseSearch(clearText: true, animate: true);
        };
        _searchBox.LostFocus += (_, _) =>
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!_disposed && _searchExpanded && string.IsNullOrWhiteSpace(_searchBox.Text))
                {
                    CollapseSearch(clearText: false, animate: true);
                }
            });
        };

        _searchClearButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
            Width = 24,
            Height = 24,
            MinWidth = 24,
            MinHeight = 24,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        AlbumTheme.StyleSubtleButton(_searchClearButton);
        ToolTipService.SetToolTip(_searchClearButton, "清除并收起搜索");
        _searchClearButton.Click += (_, _) => CollapseSearch(clearText: true, animate: true);

        _searchHost = new Grid
        {
            Height = 32,
            Width = 0,
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        _searchHost.Children.Add(_searchBox);
        _searchHost.Children.Add(_searchClearButton);

        _selectButton = AlbumTheme.ActionButton("选择");
        _selectButton.Height = 32;
        _selectButton.Click += (_, _) => EnterSelectionMode();
        _historyButton = AlbumTheme.ActionButton("整理", "\uE81C");
        _historyButton.Height = 32;
        ToolTipService.SetToolTip(_historyButton, "扫描并整理 Magpie / 其他截图工具与重复原图");
        _historyButton.Click += (_, _) => OpenHistoryOrganizer();

        _selectionCountText = new TextBlock
        {
            Text = "已选 0 张",
            FontSize = 13,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _selectionCountHost = new Border
        {
            Height = 32,
            MinWidth = 76,
            Padding = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _selectionCountText
        };
        _selectAllButton = AlbumTheme.ActionButton("全选");
        _selectAllButton.Width = 78;
        _selectAllButton.MinWidth = 78;
        _selectAllButton.Height = 32;
        _selectAllButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _selectAllButton.Click += (_, _) => ToggleSelectAllVisible();
        _batchAssignButton = AlbumTheme.ActionButton("归属", "\uE8EC");
        _batchAssignButton.Height = 32;
        ToolTipService.SetToolTip(_batchAssignButton, "将已选截图归属到指定游戏");
        _batchAssignButton.Click += async (_, _) => await BatchReassignAsync();
        _batchFavoriteButton = AlbumTheme.IconButton("\uE734", "批量收藏 / 取消收藏");
        _batchFavoriteButton.Click += async (_, _) => await BatchToggleFavoriteAsync();
        _batchDeleteButton = AlbumTheme.IconButton("\uE74D", "删除已选截图");
        _batchDeleteButton.Click += async (_, _) => await BatchDeleteAsync();
        _doneSelectingButton = AlbumTheme.ActionButton("完成");
        _doneSelectingButton.Height = 32;
        _doneSelectingButton.Click += (_, _) => ExitSelectionMode();

        _headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _headerActions.Children.Add(_searchToggleButton);
        _headerActions.Children.Add(_searchHost);
        _headerActions.Children.Add(_selectButton);
        _headerActions.Children.Add(_historyButton);
        _headerActions.Children.Add(_selectionCountHost);
        _headerActions.Children.Add(_selectAllButton);
        _headerActions.Children.Add(_batchAssignButton);
        _headerActions.Children.Add(_batchFavoriteButton);
        _headerActions.Children.Add(_batchDeleteButton);
        _headerActions.Children.Add(_doneSelectingButton);

        Grid.SetColumn(_headerLeft, 0);
        Grid.SetColumn(_headerActions, 1);
        _headerLayout.Children.Add(_headerLeft);
        _headerLayout.Children.Add(_headerActions);
        _header.Children.Add(_headerLayout);
        _header.SizeChanged += OnHeaderSizeChanged;
        Grid.SetRow(_header, 0);
        _root.Children.Add(_header);

        _contentPanel = new StackPanel
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Spacing = 14,
            Padding = new Thickness(0, 4, 22, 24)
        };
        _missingBannerIcon = new FontIcon
        {
            Glyph = "\uE7BA",
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        };
        _missingBannerTitle = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };
        _missingBannerMessage = new TextBlock
        {
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        var missingTextPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        missingTextPanel.Children.Add(_missingBannerIcon);
        missingTextPanel.Children.Add(_missingBannerTitle);
        missingTextPanel.Children.Add(_missingBannerMessage);

        _locateMissingButton = new Button
        {
            Content = "查看失联项",
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 1),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius)
        };
        _locateMissingButton.Click += (_, _) => ToggleMissingFilter();

        _pruneMissingButton = new Button
        {
            Content = "清理失联记录",
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 1),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius)
        };
        _pruneMissingButton.Click += async (_, _) => await PruneMissingRecordsAsync();

        _dismissMissingBannerButton = AlbumTheme.IconButton("\uE711", "关闭提示", 28);

        var missingActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        missingActions.Children.Add(_locateMissingButton);
        missingActions.Children.Add(_pruneMissingButton);
        missingActions.Children.Add(_dismissMissingBannerButton);

        var missingBannerGrid = new Grid { ColumnSpacing = 12 };
        missingBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        missingBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(missingTextPanel, 0);
        Grid.SetColumn(missingActions, 1);
        missingBannerGrid.Children.Add(missingTextPanel);
        missingBannerGrid.Children.Add(missingActions);

        _missingFilesBanner = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 9, 10, 9),
            Visibility = Visibility.Collapsed,
            Child = missingBannerGrid
        };
        _dismissMissingBannerButton.Click += (_, _) =>
        {
            if (_onlyMissingFilter)
            {
                ExitMissingFilter(rerender: true);
            }

            _missingFilesBanner.Visibility = Visibility.Collapsed;
            if (_missingFilesBanner.Tag is int count)
            {
                _dismissedMissingCount = count;
            }
            else if (_missingFilesBanner.Tag is string tag && string.Equals(tag, "archive_root_missing", StringComparison.Ordinal))
            {
                _dismissedArchiveRootMissing = true;
            }
        };
        _gridViewHost = new StackPanel
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Spacing = 14
        };
        _gamesViewHost = new StackPanel
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Spacing = 14,
            Visibility = Visibility.Collapsed
        };
        _contentPanel.Children.Add(_missingFilesBanner);
        _contentPanel.Children.Add(_gridViewHost);
        _contentPanel.Children.Add(_gamesViewHost);
        _scrollViewer = new ScrollViewer
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _contentPanel
        };
        Grid.SetRow(_scrollViewer, 1);
        _root.Children.Add(_scrollViewer);

        _pageStatusText = new TextBlock
        {
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 460
        };
        _pageStatusActionButton = new Button
        {
            FontSize = 12,
            Padding = new Thickness(8, 2, 8, 3),
            MinHeight = 24,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Visibility = Visibility.Collapsed
        };
        _pageStatusActionButton.Click += (_, _) =>
        {
            Action? action = _pageStatusAction;
            HidePageStatus();
            action?.Invoke();
        };
        var pageStatusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        pageStatusRow.Children.Add(_pageStatusText);
        pageStatusRow.Children.Add(_pageStatusActionButton);
        _pageStatusToast = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 18),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = pageStatusRow
        };
        Grid.SetRow(_pageStatusToast, 1);
        Canvas.SetZIndex(_pageStatusToast, 90);
        _root.Children.Add(_pageStatusToast);
        _gridLazyLoader = new ViewportLazyLoader(
            _scrollViewer,
            () => string.Equals(_activeView, "grid", StringComparison.Ordinal),
            enableIdlePrewarm: true,
            maxIdlePrewarmCount: 420);
        _gamesLazyLoader = new ViewportLazyLoader(
            _scrollViewer,
            () => string.Equals(_activeView, "games", StringComparison.Ordinal));

        Content = _root;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
        PreviewKeyDown += OnPreviewKeyDown;

        ApplyCurrentTheme();
        RefreshFilterLabels();
        RefreshSelectionToolbar();
        TryPreRenderFromCache();
    }

    private LightboxOverlay EnsureLightbox()
    {
        if (_lightbox is null)
        {
            _lightbox = new LightboxOverlay(ShowDialogGuardedAsync, OnLightboxClosed, Plugin.SafeLog);
            Grid.SetRowSpan(_lightbox, 2);
            Canvas.SetZIndex(_lightbox, 100);
            _root.Children.Add(_lightbox);
        }

        return _lightbox;
    }

    private HistoryOrganizerOverlay EnsureHistoryOverlay()
    {
        if (_historyOverlay is null)
        {
            _historyOverlay = new HistoryOrganizerOverlay(ShowDialogGuardedAsync, OnHistoryOrganizerClosed, Plugin.SafeLog);
            Grid.SetRowSpan(_historyOverlay, 2);
            Canvas.SetZIndex(_historyOverlay, 101);
            _root.Children.Add(_historyOverlay);
        }

        return _historyOverlay;
    }

    private void TryPreRenderFromCache()
    {
        if (!_cacheValid || ReadIndexWriteTicks() != _cachedIndexWriteTicks)
        {
            return;
        }

        RestorePersistedUiState();
        ApplyCachedSnapshot();
        double savedOffset = _persistedScrollOffset;
        RenderActiveViewCore(
            resetScroll: false,
            scrollOffsetOverride: savedOffset,
            scrollAnchor: null,
            allowBeforeLoaded: true);
        if (savedOffset > 0)
        {
            _pendingInitialScrollOffset = savedOffset;
        }
    }

    internal static void InvalidateCache()
    {
        _cacheValid = false;
        _lastMissingCheckUtcTicks = 0;
        _lastMissingIdsSnapshot = null;
    }

    internal static void CloseActiveInstances()
    {
        var pages = new HashSet<ScreenshotAlbumPage>();
        lock (ActivePagesLock)
        {
            foreach (ScreenshotAlbumPage page in ActivePages)
            {
                pages.Add(page);
            }

            for (int index = AllInstances.Count - 1; index >= 0; index--)
            {
                if (index >= AllInstances.Count)
                {
                    continue;
                }

                if (AllInstances[index].TryGetTarget(out ScreenshotAlbumPage? page))
                {
                    pages.Add(page);
                }
                else
                {
                    AllInstances.RemoveAt(index);
                }
            }

            ActivePages.Clear();
            AllInstances.Clear();
        }

        foreach (ScreenshotAlbumPage page in pages)
        {
            page.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Disabled;
            page.Cleanup(permanently: true);
        }

        _persistedActiveView = "grid";
        _persistedSelectedGameKey = null;
        _persistedMediaFilter = "all";
        _persistedSearchText = string.Empty;
        _persistedScrollOffset = 0;
        _cachedIndexWriteTicks = 0;
        _cacheValid = false;
        _lastMissingCheckUtcTicks = 0;
        _lastMissingCheckIndexTicks = 0;
        _lastMissingIdsSnapshot = null;
        _cachedRecords = null;
        _cachedGames = null;
        _cachedGamesByUuid = null;
        _cachedSettings = null;
        ThumbnailLoader.Clear();
    }

    internal async Task<ContentDialogResult> ShowDialogGuardedAsync(ContentDialog dialog)
    {
        if (_dialogOpen || XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        _dialogOpen = true;
        try
        {
            dialog.XamlRoot = XamlRoot;
            ElementTheme theme = ResolveCurrentTheme();
            if (theme is ElementTheme.Dark or ElementTheme.Light)
            {
                dialog.RequestedTheme = theme;
            }

            Style? dialogStyle = AlbumTheme.ResolveContentDialogStyle();
            if (dialogStyle is not null)
            {
                dialog.Style = dialogStyle;
            }

            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"显示对话框失败: {ex.Message}");
            return ContentDialogResult.None;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen)
        {
            return;
        }

        if (e.Key == VirtualKey.F &&
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down &&
            !_multiSelectMode &&
            !_isGameFilterFlyoutOpen &&
            _lightbox?.IsOpen != true &&
            _historyOverlay?.IsOpen != true)
        {
            ExpandSearch(animate: true);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.F5 &&
            !_isGameFilterFlyoutOpen &&
            _lightbox?.IsOpen != true &&
            _historyOverlay?.IsOpen != true)
        {
            RefreshAlbum();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_isGameFilterFlyoutOpen)
            {
                _gameFilterFlyout.Hide();
                e.Handled = true;
            }
            else if (_lightbox?.IsOpen == true)
            {
                _lightbox.Close();
                e.Handled = true;
            }
            else if (_historyOverlay?.IsOpen == true)
            {
                _historyOverlay.CloseFromKeyboard();
                e.Handled = true;
            }
            else if (_multiSelectMode)
            {
                ExitSelectionMode();
                e.Handled = true;
            }

            return;
        }

        if (_lightbox?.IsOpen != true || IsKeyboardFocusInTextBox())
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left:
                _lightbox.Navigate(-1);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _lightbox.Navigate(1);
                e.Handled = true;
                break;
            case VirtualKey.Delete:
                _ = _lightbox.RequestDeleteAsync();
                e.Handled = true;
                break;
        }
    }

    private bool IsKeyboardFocusInTextBox()
    {
        try
        {
            DependencyObject? focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            while (focused is not null)
            {
                if (focused is TextBox)
                {
                    return true;
                }

                focused = VisualTreeHelper.GetParent(focused);
            }
        }
        catch
        {
        }

        return false;
    }

    private void OnHeaderSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool narrow = args.NewSize.Width < 960;
        if (narrow == (Grid.GetRow(_headerActions) == 1))
        {
            return;
        }

        Grid.SetRow(_headerActions, narrow ? 1 : 0);
        Grid.SetColumn(_headerActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(_headerActions, narrow ? 2 : 1);
        _headerActions.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        _headerActions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        lock (ActivePagesLock)
        {
            ActivePages.Add(this);
        }

        if (Plugin.Archive is { } archive)
        {
            archive.IndexChanged -= OnArchiveIndexChanged;
            archive.IndexChanged += OnArchiveIndexChanged;
        }

        AttachWindowThemeListener();
        ElementTheme previousTheme = _lastAppliedTheme;
        ApplyCurrentTheme();
        if (previousTheme != ElementTheme.Default && previousTheme != _lastAppliedTheme)
        {
            MarkAllViewsDirty();
        }

        _hasLoadedOnce = true;
        _isPageLoaded = true;

        long currentIndexTicks = ReadIndexWriteTicks();
        bool indexUnchanged = currentIndexTicks == _cachedIndexWriteTicks;
        RestorePersistedUiState();
        bool restoredFromCache = _cacheValid && indexUnchanged && HasActiveViewContent();
        if (restoredFromCache && !_refreshPending)
        {
            ApplyCachedSnapshot();
            if (!IsViewDirty(_activeView))
            {
                RefreshFilterLabels();
                RefreshSelectionToolbar();
                _gridViewCts ??= new CancellationTokenSource();
                _gamesViewCts ??= new CancellationTokenSource();
                _gridLazyLoader.Resume(_gridViewCts.Token);
                _gamesLazyLoader.Resume(_gamesViewCts.Token);
                if (_pendingInitialScrollOffset is double initialOffset)
                {
                    _pendingInitialScrollOffset = null;
                    RestoreViewScrollOffset(_activeView, initialOffset, _renderVersion);
                }

                ScheduleMissingFilesCheck();
                return;
            }
        }

        _refreshPending = false;
        _pendingInitialScrollOffset = null;
        if (_cacheValid && indexUnchanged)
        {
            ApplyCachedSnapshot();
            ScheduleMissingFilesCheck();
        }
        else
        {
            ReloadData();
        }

        RenderActiveView(resetScroll: false, scrollOffsetOverride: _persistedScrollOffset);
    }

    private void SavePersistedUiState(double? activeScrollOffset = null)
    {
        _persistedActiveView = _activeView;
        _persistedSelectedGameKey = _selectedGameKey;
        _persistedMediaFilter = _mediaFilter;
        _persistedSearchText = _searchText;
        double scrollOffset = activeScrollOffset ??
                              (_scrollViewer.Visibility == Visibility.Visible
                                  ? _scrollViewer.VerticalOffset
                                  : GetViewScrollOffset(_activeView));
        if (!double.IsNaN(scrollOffset) && scrollOffset >= 0)
        {
            _persistedScrollOffset = scrollOffset;
            SaveViewScrollOffset(_activeView, scrollOffset);
        }
    }

    private void RestorePersistedUiState()
    {
        _activeView = string.Equals(_persistedActiveView, "games", StringComparison.Ordinal) ? "games" : "grid";
        ApplyActiveViewHostVisibility();
        SetSelectedGameKey(_persistedSelectedGameKey);
        string restoredMediaFilter = NormalizeMediaFilter(_persistedMediaFilter);
        if (string.Equals(restoredMediaFilter, "unclassified", StringComparison.Ordinal) &&
            (string.Equals(_activeView, "games", StringComparison.Ordinal) || HasSpecificGameFilter()))
        {
            restoredMediaFilter = "all";
        }

        SetMediaFilterSilently(restoredMediaFilter);
        string nextSearchText = _persistedSearchText ?? string.Empty;
        if (!string.Equals(_searchText, nextSearchText, StringComparison.Ordinal))
        {
            _searchText = nextSearchText;
            MarkAllViewsDirty();
        }

        if (!string.Equals(_searchBox.Text, _searchText, StringComparison.Ordinal))
        {
            _suppressSearchChange = true;
            try
            {
                _searchBox.Text = _searchText;
            }
            finally
            {
                _suppressSearchChange = false;
            }
        }

        UpdateViewToggleStyles();
        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            ExpandSearch(animate: false, focusSearch: false);
        }
        else
        {
            CollapseSearch(clearText: false, animate: false);
        }
    }

    private void ApplyCachedSnapshot()
    {
        bool snapshotChanged = !ReferenceEquals(_records, _cachedRecords) ||
                               !ReferenceEquals(_games, _cachedGames) ||
                               !ReferenceEquals(_gamesByUuid, _cachedGamesByUuid);
        _settings = _cachedSettings ?? new AlbumSettings();
        _records = _cachedRecords ?? new List<ScreenshotRecord>();
        _games = _cachedGames ?? new List<HostGameInfo>();
        _gamesByUuid = _cachedGamesByUuid ?? new Dictionary<Guid, HostGameInfo>();
        if (snapshotChanged)
        {
            MarkAllViewsDirty();
        }

        RefreshFilterLabels();
        RefreshSelectionToolbar();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        SavePersistedUiState();
        Cleanup(permanently: false);
    }

    private void Cleanup(bool permanently)
    {
        _isPageLoaded = false;
        if (Plugin.Archive is { } archive)
        {
            archive.IndexChanged -= OnArchiveIndexChanged;
        }

        DetachWindowThemeListener();
        CancelViewLoads();
        if (permanently)
        {
            _gridLazyLoader.Reset(CancellationToken.None);
            _gamesLazyLoader.Reset(CancellationToken.None);
        }
        else
        {
            _gridLazyLoader.Pause();
            _gamesLazyLoader.Pause();
            if (_gridBatchIncomplete)
            {
                _gridDirty = true;
            }

            if (_gamesBatchIncomplete)
            {
                _gamesDirty = true;
            }
        }

        CancelRefresh();
        CancelSearch();
        CancelMissingFilesCheck();
        HidePageStatus();
        _gameFilterFlyout.Hide();
        _lightbox?.Close(notifyClosed: false);
        _historyOverlay?.CloseForUninstall(permanently);
        _header.Visibility = Visibility.Visible;
        _scrollViewer.Visibility = Visibility.Visible;
        lock (ActivePagesLock)
        {
            ActivePages.Remove(this);
            if (permanently)
            {
                AllInstances.RemoveAll(reference =>
                    !reference.TryGetTarget(out ScreenshotAlbumPage? page) ||
                    ReferenceEquals(page, this));
            }
        }

        if (permanently)
        {
            _disposed = true;
            _gridRenderVersion++;
            _gridDirty = true;
            _gamesDirty = true;
            _searchStoryboard?.Stop();
            _searchStoryboard = null;
            _gridLazyLoader.Dispose();
            _gamesLazyLoader.Dispose();
            _gridViewHost.Children.Clear();
            _gamesViewHost.Children.Clear();
            _contentPanel.Children.Clear();
            _tileRefs.Clear();
            _gridViewCts = null;
            _gamesViewCts = null;
            _refreshCts = null;
            _searchCts = null;
        }
    }

    private void AttachWindowThemeListener()
    {
        DetachWindowThemeListener();
        try
        {
            if (Plugin.HostApi?.GetMainWindow()?.Content is FrameworkElement root)
            {
                _windowRootElement = root;
                _windowRootElement.ActualThemeChanged += OnActualThemeChanged;
            }
        }
        catch
        {
        }
    }

    private void DetachWindowThemeListener()
    {
        if (_windowRootElement is not null)
        {
            _windowRootElement.ActualThemeChanged -= OnActualThemeChanged;
        }

        _windowRootElement = null;
    }

    private ElementTheme ResolveCurrentTheme()
    {
        if (_windowRootElement?.ActualTheme is ElementTheme.Dark or ElementTheme.Light)
        {
            return _windowRootElement.ActualTheme;
        }

        try
        {
            if (Plugin.HostApi?.GetMainWindow()?.Content is FrameworkElement mainRoot &&
                mainRoot.ActualTheme is ElementTheme.Dark or ElementTheme.Light)
            {
                return mainRoot.ActualTheme;
            }
        }
        catch
        {
        }

        if (ActualTheme is ElementTheme.Dark or ElementTheme.Light)
        {
            return ActualTheme;
        }

        return Application.Current?.RequestedTheme == ApplicationTheme.Light
            ? ElementTheme.Light
            : ElementTheme.Dark;
    }

    private void ApplyCurrentTheme()
    {
        ElementTheme theme = ResolveCurrentTheme();
        bool unchanged = _toolbarThemeApplied && _lastAppliedTheme == theme;
        _lastAppliedTheme = theme;
        AlbumTheme.SetCurrentTheme(theme);
        if (!unchanged)
        {
            _toolbarThemeApplied = true;
            RefreshToolbarTheme();
        }
    }

    private void RefreshToolbarTheme()
    {
        CornerRadius controlRadius = new(AlbumTheme.ControlCornerRadius);
        Brush inputFill = AlbumTheme.GetBrush(null, AlbumTheme.ControlFill);
        Brush inputHover = AlbumTheme.GetBrush(null, AlbumTheme.CardBackground);
        Brush inputStroke = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        Brush placeholderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Muted);
        _searchBox.CornerRadius = controlRadius;
        _searchBox.Background = inputFill;
        _searchBox.BorderBrush = inputStroke;
        _searchBox.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlBackground", inputFill);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlBackgroundPointerOver", inputHover);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlBackgroundFocused", inputHover);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlPlaceholderForeground", placeholderBrush);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlPlaceholderForegroundPointerOver", placeholderBrush);
        AlbumTheme.SetResourceBrush(_searchBox, "TextControlPlaceholderForegroundFocused", placeholderBrush);
        UpdateViewToggleStyles();
        ApplyDropdownButtonStyle(_gameFilterButton);
        ApplyDropdownButtonStyle(_mediaFilterButton);
        _gameFilterText.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        _gameFilterChevron.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);
        _mediaFilterText.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        _mediaFilterChevron.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);
        _gameActionsDivider.Background = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        _selectionCountText.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);

        AlbumTheme.StyleSubtleButton(_searchToggleButton);
        AlbumTheme.StyleSubtleButton(_searchClearButton);
        AlbumTheme.StyleSubtleButton(_selectButton);
        AlbumTheme.StyleSubtleButton(_historyButton);
        AlbumTheme.StyleSubtleButton(_selectAllButton);
        AlbumTheme.StyleSubtleButton(_doneSelectingButton);
        AlbumTheme.StyleSubtleButton(_openGameFolderButton);
        AlbumTheme.StyleSubtleButton(_openGameDetailButton);
        AlbumTheme.StyleSubtleButton(_batchFavoriteButton);
        AlbumTheme.StyleSubtleButton(_batchDeleteButton);
        AlbumTheme.StyleSubtleButton(_batchAssignButton);
        ApplyMissingBannerTheme();
        ApplyPageStatusTheme();
    }

    private void UpdateViewToggleStyles()
    {
        ApplyViewModeButtonStyle(_gridViewButton, string.Equals(_activeView, "grid", StringComparison.Ordinal));
        ApplyViewModeButtonStyle(_gamesViewButton, string.Equals(_activeView, "games", StringComparison.Ordinal));
    }

    private static void ApplyViewModeButtonStyle(Button button, bool active)
    {
        Brush transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Brush foreground = AlbumTheme.GetBrush(null, active ? AlbumTheme.Primary : AlbumTheme.Secondary);
        Brush foregroundHover = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        Brush background = active
            ? AlbumTheme.GetBrush(null, AlbumTheme.ControlFill)
            : transparent;
        Brush hover = AlbumTheme.GetBrush(null, AlbumTheme.CardBackground);
        Brush pressed = AlbumTheme.GetBrush(null, AlbumTheme.Layer);
        Brush border = active ? AlbumTheme.GetBrush(null, AlbumTheme.Stroke) : transparent;
        SetButtonPalette(
            button,
            background,
            hover,
            pressed,
            background,
            foreground,
            foregroundHover,
            foregroundHover,
            AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            border,
            AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            border);
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius);
        if (button.Content is FontIcon icon)
        {
            icon.Foreground = foreground;
        }
    }

    private static void ApplyDropdownButtonStyle(Button button)
    {
        Brush background = AlbumTheme.GetBrush(null, AlbumTheme.ControlFill);
        Brush hover = AlbumTheme.GetBrush(null, AlbumTheme.CardBackground);
        Brush pressed = AlbumTheme.GetBrush(null, AlbumTheme.Layer);
        Brush foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        Brush muted = AlbumTheme.GetBrush(null, AlbumTheme.Muted);
        Brush border = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        SetButtonPalette(
            button,
            background,
            hover,
            pressed,
            background,
            foreground,
            foreground,
            foreground,
            muted,
            border,
            border,
            border,
            border);
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius);
    }

    private static void SetButtonPalette(
        Button button,
        Brush background,
        Brush hoverBackground,
        Brush pressedBackground,
        Brush disabledBackground,
        Brush foreground,
        Brush hoverForeground,
        Brush pressedForeground,
        Brush disabledForeground,
        Brush border,
        Brush hoverBorder,
        Brush pressedBorder,
        Brush disabledBorder)
    {
        button.Background = background;
        button.Foreground = foreground;
        button.BorderBrush = border;
        AlbumTheme.SetResourceBrush(button, "ButtonBackground", background);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPointerOver", hoverBackground);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPressed", pressedBackground);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundDisabled", disabledBackground);
        AlbumTheme.SetResourceBrush(button, "ButtonForeground", foreground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPointerOver", hoverForeground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPressed", pressedForeground);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundDisabled", disabledForeground);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrush", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPointerOver", hoverBorder);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPressed", pressedBorder);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushDisabled", disabledBorder);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ElementTheme nextTheme = ResolveCurrentTheme();
        if (nextTheme == _lastAppliedTheme)
        {
            return;
        }

        ApplyCurrentTheme();
        MarkAllViewsDirty();
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        _lightbox?.RefreshTheme();
        _historyOverlay?.RefreshTheme();
        if (_lightbox?.IsOpen == true || _historyOverlay?.IsOpen == true)
        {
            _refreshPending = true;
            return;
        }

        RenderActiveView(resetScroll: false);
    }

    private void OnArchiveIndexChanged()
    {
        _cacheValid = false;
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        if (DispatcherQueue is { } queue)
        {
            queue.TryEnqueue(ScheduleDebouncedRefresh);
        }
        else
        {
            Plugin.HostApi?.InvokeOnMainThread(ScheduleDebouncedRefresh);
        }
    }

    private async void ScheduleDebouncedRefresh()
    {
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        CancelRefresh();
        _refreshCts = new CancellationTokenSource();
        CancellationToken ct = _refreshCts.Token;
        try
        {
            await Task.Delay(300, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !_isPageLoaded || _disposed)
        {
            return;
        }

        ReloadData();
        if (_lightbox?.IsOpen == true || _historyOverlay?.IsOpen == true || _dialogOpen || _isBatchBusy)
        {
            _refreshPending = true;
            return;
        }

        _refreshPending = false;
        RenderActiveView(resetScroll: false);
    }

    private void OnLightboxClosed(bool hasMutations)
    {
        List<GridScrollAnchor>? preLightboxAnchors = _preLightboxAnchors;
        _preLightboxAnchors = null;
        _header.Visibility = Visibility.Visible;
        _scrollViewer.Visibility = Visibility.Visible;
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        double savedOffset = GetViewScrollOffset(_activeView);
        if (!hasMutations && !_refreshPending)
        {
            if (savedOffset > 0)
            {
                RestoreViewScrollOffset(_activeView, savedOffset, _renderVersion);
            }

            return;
        }

        CancelRefresh();
        _refreshPending = false;
        ReloadData();
        GridScrollAnchor? resolvedAnchor = ResolveSurvivingGridAnchor(preLightboxAnchors);
        RenderActiveView(resetScroll: false, scrollOffsetOverride: savedOffset, scrollAnchor: resolvedAnchor);
    }

    private void OnHistoryOrganizerClosed(bool refreshAlbum)
    {
        _header.Visibility = Visibility.Visible;
        _scrollViewer.Visibility = Visibility.Visible;
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        if (!refreshAlbum && !_refreshPending)
        {
            return;
        }

        CancelRefresh();
        _refreshPending = false;
        ReloadData();
        RenderActiveView(resetScroll: false);
    }

    private void RefreshAlbum()
    {
        if (!_isPageLoaded || _disposed || _isBatchBusy)
        {
            return;
        }

        CancelRefresh();
        _refreshPending = false;
        ReloadData();
        RenderActiveView(resetScroll: false);
    }

    private void OpenHistoryOrganizer()
    {
        if (_lightbox?.IsOpen == true || _dialogOpen || _historyOverlay?.IsOpen == true || _isBatchBusy)
        {
            return;
        }

        HidePageStatus();
        _header.Visibility = Visibility.Collapsed;
        _scrollViewer.Visibility = Visibility.Collapsed;
        _ = EnsureHistoryOverlay().OpenAsync();
    }

    private void ReloadData()
    {
        try
        {
            _settings = Plugin.Store.LoadSettings();
        }
        catch
        {
            _settings = new AlbumSettings();
        }

        try
        {
            _records = Plugin.Store.LoadIndex()
                .Where(static record => record is not null && !string.IsNullOrWhiteSpace(record.RelativePath))
                .OrderByDescending(static record => record.CapturedAt)
                .ThenByDescending(static record => record.ArchivedAt)
                .ToList();
        }
        catch
        {
            _records = new List<ScreenshotRecord>();
        }

        try
        {
            _games = Plugin.HostApi is { } hostApi
                ? Plugin.Catalog.Extract(hostApi)
                : new List<HostGameInfo>();
        }
        catch
        {
            _games = new List<HostGameInfo>();
        }

        _gamesByUuid = _games
            .Where(static game => game is not null && game.Uuid != Guid.Empty)
            .GroupBy(static game => game.Uuid)
            .ToDictionary(static group => group.Key, static group => group.First());

        if (_selectedGameKey is not null)
        {
            bool hasRecords = _records.Any(record =>
                !IsUnclassified(record) &&
                string.Equals(GetGameGroupKey(record), _selectedGameKey, StringComparison.Ordinal));
            bool hasLiveGame = TryGetSelectedGameUuid(out Guid selectedUuid) &&
                               _gamesByUuid.ContainsKey(selectedUuid);
            if (!hasRecords && !hasLiveGame)
            {
                _selectedGameKey = null;
            }
        }

        if (_selectedRecordIds.Count > 0)
        {
            var validIds = new HashSet<string>(_records.Select(static record => record.Id), StringComparer.Ordinal);
            _selectedRecordIds.RemoveWhere(id => !validIds.Contains(id));
        }

        _cachedSettings = _settings;
        _cachedRecords = _records;
        _cachedGames = _games;
        _cachedGamesByUuid = _gamesByUuid;
        _cachedIndexWriteTicks = ReadIndexWriteTicks();
        _cacheValid = true;
        MarkAllViewsDirty();

        RefreshFilterLabels();
        RefreshSelectionToolbar();
        ScheduleMissingFilesCheck(force: true);
    }

    private static long ReadIndexWriteTicks()
    {
        try
        {
            string path = Plugin.Store.IndexFilePath;
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private void RefreshFilterLabels()
    {
        int unclassifiedCount = _records.Count(IsUnclassified);
        _mediaUnclassifiedItem.Text = unclassifiedCount > 0
            ? $"待归类 ({unclassifiedCount})"
            : "待归类";
        UpdateMediaFilterVisuals();

        string gameDisplayName = ResolveSelectedGameDisplayName();
        _gameFilterText.Text = gameDisplayName;
        bool showGameActions = HasSpecificGameFilter();
        ToolTipService.SetToolTip(
            _gameFilterButton,
            showGameActions
                ? $"{gameDisplayName}（点击切换筛选游戏）"
                : "筛选游戏（按最后运行时间排序）");
        _gameActionsPanel.Visibility = showGameActions ? Visibility.Visible : Visibility.Collapsed;
        _openGameFolderButton.IsEnabled = showGameActions && FindSelectedGameRecord() is not null;
        _openGameDetailButton.IsEnabled = showGameActions && ResolveSelectedHostGame() is not null;
        _headerLeft.InvalidateMeasure();
    }

    private void RefreshSelectionToolbar()
    {
        Visibility normalVisibility = _multiSelectMode ? Visibility.Collapsed : Visibility.Visible;
        Visibility selectionVisibility = _multiSelectMode ? Visibility.Visible : Visibility.Collapsed;

        _searchToggleButton.Visibility = !_multiSelectMode && !_searchExpanded
            ? Visibility.Visible
            : Visibility.Collapsed;
        _searchHost.Visibility = !_multiSelectMode && _searchExpanded
            ? Visibility.Visible
            : Visibility.Collapsed;
        _selectButton.Visibility = normalVisibility;
        _historyButton.Visibility = normalVisibility;
        _selectionCountHost.Visibility = selectionVisibility;
        _selectAllButton.Visibility = selectionVisibility;
        _batchAssignButton.Visibility = selectionVisibility;
        _batchFavoriteButton.Visibility = selectionVisibility;
        _batchDeleteButton.Visibility = selectionVisibility;
        _doneSelectingButton.Visibility = selectionVisibility;

        int selectedCount = _selectedRecordIds.Count;
        bool allVisibleSelected = _visibleGridRecords.Count > 0 &&
                                  _visibleGridRecords.All(record => _selectedRecordIds.Contains(record.Id));
        bool hasVisibleGrid = string.Equals(_activeView, "grid", StringComparison.Ordinal) &&
                              _visibleGridRecords.Count > 0;
        _gridViewButton.IsEnabled = !_isBatchBusy;
        _gamesViewButton.IsEnabled = !_isBatchBusy;
        _gameFilterButton.IsEnabled = !_isBatchBusy;
        _mediaFilterButton.IsEnabled = !_isBatchBusy;
        _searchToggleButton.IsEnabled = !_isBatchBusy;
        _searchBox.IsEnabled = !_isBatchBusy;
        _searchClearButton.IsEnabled = !_isBatchBusy;
        _selectionCountText.Text = _isBatchBusy ? "正在处理…" : $"已选 {selectedCount} 张";
        _selectButton.IsEnabled = !_isBatchBusy && hasVisibleGrid;
        _historyButton.IsEnabled = !_isBatchBusy;
        _selectAllButton.Content = AlbumTheme.ButtonContent(allVisibleSelected ? "取消全选" : "全选");
        _selectAllButton.IsEnabled = !_isBatchBusy && _visibleGridRecords.Count > 0;
        _batchAssignButton.IsEnabled = !_isBatchBusy && selectedCount > 0;
        _batchFavoriteButton.IsEnabled = !_isBatchBusy && selectedCount > 0;
        _batchDeleteButton.IsEnabled = !_isBatchBusy && selectedCount > 0;
        _doneSelectingButton.IsEnabled = !_isBatchBusy;
    }

    private void ExpandSearch(bool animate = true)
    {
        ExpandSearch(animate, focusSearch: true);
    }

    private void ExpandSearch(bool animate, bool focusSearch)
    {
        _searchStoryboard?.Stop();
        _searchStoryboard = null;
        _searchExpanded = true;
        _searchToggleButton.Visibility = Visibility.Collapsed;
        _searchHost.Visibility = Visibility.Visible;
        _searchClearButton.Visibility = string.IsNullOrEmpty(_searchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (animate)
        {
            _searchHost.Width = 76;
            _searchHost.Opacity = 0.6;

            var widthAnimation = new DoubleAnimation
            {
                From = 76,
                To = 220,
                Duration = new Duration(TimeSpan.FromMilliseconds(190)),
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(widthAnimation, _searchHost);
            Storyboard.SetTargetProperty(widthAnimation, nameof(FrameworkElement.Width));

            var opacityAnimation = new DoubleAnimation
            {
                From = 0.6,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(140)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(opacityAnimation, _searchHost);
            Storyboard.SetTargetProperty(opacityAnimation, nameof(UIElement.Opacity));

            var storyboard = new Storyboard();
            storyboard.Children.Add(widthAnimation);
            storyboard.Children.Add(opacityAnimation);
            _searchStoryboard = storyboard;
            storyboard.Completed += (_, _) =>
            {
                if (ReferenceEquals(_searchStoryboard, storyboard))
                {
                    _searchStoryboard = null;
                }
            };
            storyboard.Begin();
        }
        else
        {
            _searchHost.Width = 220;
            _searchHost.Opacity = 1;
        }

        if (focusSearch)
        {
            _searchBox.Focus(FocusState.Programmatic);
        }
    }

    private void CollapseSearch(bool clearText, bool animate = true)
    {
        _searchStoryboard?.Stop();
        _searchStoryboard = null;

        if (clearText && !string.IsNullOrEmpty(_searchBox.Text))
        {
            _searchBox.Text = string.Empty;
        }

        _searchExpanded = false;
        if (!animate)
        {
            _searchHost.Visibility = Visibility.Collapsed;
            _searchHost.Width = 0;
            _searchHost.Opacity = 0;
            if (!_multiSelectMode)
            {
                _searchToggleButton.Visibility = Visibility.Visible;
            }
            return;
        }

        double startWidth = _searchHost.ActualWidth > 0 ? _searchHost.ActualWidth : 220;
        double startOpacity = _searchHost.Opacity;
        var widthAnimation = new DoubleAnimation
        {
            From = startWidth,
            To = 76,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(widthAnimation, _searchHost);
        Storyboard.SetTargetProperty(widthAnimation, nameof(FrameworkElement.Width));

        var opacityAnimation = new DoubleAnimation
        {
            From = startOpacity,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(120)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(opacityAnimation, _searchHost);
        Storyboard.SetTargetProperty(opacityAnimation, nameof(UIElement.Opacity));

        var storyboard = new Storyboard();
        storyboard.Children.Add(widthAnimation);
        storyboard.Children.Add(opacityAnimation);
        _searchStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_searchStoryboard, storyboard))
            {
                return;
            }

            _searchStoryboard = null;
            if (_searchExpanded)
            {
                return;
            }

            _searchHost.Visibility = Visibility.Collapsed;
            _searchHost.Width = 0;
            _searchHost.Opacity = 0;
            if (!_multiSelectMode)
            {
                _searchToggleButton.Visibility = Visibility.Visible;
            }
        };
        storyboard.Begin();
    }

    private void OnMediaFilterItemClick(object sender, RoutedEventArgs args)
    {
        if (_updatingToolbar || sender is not ToggleMenuFlyoutItem { Tag: string rawFilter })
        {
            return;
        }

        string filter = NormalizeMediaFilter(rawFilter);
        if (string.Equals(filter, "unclassified", StringComparison.Ordinal) && HasSpecificGameFilter())
        {
            UpdateMediaFilterVisuals();
            return;
        }

        bool exitedMissing = ExitMissingFilter(rerender: false);
        if (!exitedMissing && string.Equals(_mediaFilter, filter, StringComparison.Ordinal))
        {
            UpdateMediaFilterVisuals();
            return;
        }

        _mediaFilter = filter;
        MarkAllViewsDirty();
        if (string.Equals(filter, "unclassified", StringComparison.Ordinal))
        {
            SetSelectedGameKey(null);
        }

        _selectedRecordIds.Clear();
        UpdateTileSelectionVisuals();
        RefreshFilterLabels();
        if (string.Equals(filter, "unclassified", StringComparison.Ordinal) &&
            !string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            SwitchToView("grid");
            return;
        }

        SavePersistedUiState();
        RenderActiveView(resetScroll: true);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        _searchClearButton.Visibility = string.IsNullOrEmpty(_searchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_suppressSearchChange)
        {
            return;
        }

        string nextSearchText = _searchBox.Text ?? string.Empty;
        if (!string.Equals(_searchText, nextSearchText, StringComparison.Ordinal))
        {
            _searchText = nextSearchText;
            MarkAllViewsDirty();
        }

        if (_selectedRecordIds.Count > 0)
        {
            _selectedRecordIds.Clear();
            UpdateTileSelectionVisuals();
            RefreshSelectionToolbar();
        }

        ScheduleSearchRender();
    }

    private async void ScheduleSearchRender()
    {
        if (!_isPageLoaded || _disposed)
        {
            return;
        }

        CancelSearch();
        _searchCts = new CancellationTokenSource();
        CancellationToken ct = _searchCts.Token;
        try
        {
            await Task.Delay(160, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !_isPageLoaded || _disposed ||
            _lightbox?.IsOpen == true || _historyOverlay?.IsOpen == true)
        {
            return;
        }

        RenderActiveView(resetScroll: false);
    }

    private List<GameFilterOption> BuildGameFilterOptions()
    {
        return _records
            .Where(static record => !IsUnclassified(record))
            .GroupBy(GetGameGroupKey)
            .Select(group =>
            {
                List<ScreenshotRecord> records = group.ToList();
                ScreenshotRecord latest = records
                    .OrderByDescending(static record => record.CapturedAt)
                    .ThenByDescending(static record => record.ArchivedAt)
                    .First();
                HostGameInfo? hostGame = ResolveGameInfo(latest);
                return new GameFilterOption(
                    group.Key,
                    ResolveGameName(latest),
                    records.Count,
                    latest.CapturedAt,
                    hostGame);
            })
            .OrderByDescending(static option => option.HostGame?.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(static option => option.LatestCapturedAt)
            .ThenBy(static option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static option => option.Key, StringComparer.Ordinal)
            .ToList();
    }

    private void ApplyGameFilterSelection(string? gameKey)
    {
        if (_isBatchBusy)
        {
            return;
        }

        bool exitedMissing = ExitMissingFilter(rerender: false);
        bool specificGame = !string.IsNullOrWhiteSpace(gameKey) &&
                            !string.Equals(gameKey, "unclassified", StringComparison.OrdinalIgnoreCase);
        string? nextGameKey = specificGame ? gameKey : null;
        bool alreadyMatches = !exitedMissing &&
                              string.Equals(_selectedGameKey, nextGameKey, StringComparison.Ordinal) &&
                              (!specificGame || string.Equals(_activeView, "grid", StringComparison.Ordinal));
        if (alreadyMatches)
        {
            return;
        }

        SetSelectedGameKey(nextGameKey);
        SavePersistedUiState();
        if (specificGame && string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal))
        {
            SetMediaFilterSilently("all");
        }

        _selectedRecordIds.Clear();
        RefreshFilterLabels();
        if (specificGame)
        {
            if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
            {
                RenderActiveView(resetScroll: true);
            }
            else
            {
                SwitchToView("grid");
            }
        }
        else if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            RenderActiveView(resetScroll: true);
        }
        else
        {
            RenderActiveView(resetScroll: false);
        }
    }

    private void OnGameFilterPicked(GamePickResult picked)
    {
        if (_isBatchBusy || !_isPageLoaded || _disposed)
        {
            return;
        }

        bool specificGame = !picked.IsAllGames &&
                            !picked.IsUnclassified &&
                            picked.Uuid is { } pickedUuid &&
                            pickedUuid != Guid.Empty;
        ApplyGameFilterSelection(specificGame
            ? "uuid:" + picked.Uuid!.Value.ToString("D")
            : null);
    }

    private static List<HostGameInfo> BuildFilterPickerGames(IReadOnlyList<GameFilterOption> gameOptions)
    {
        var games = new List<HostGameInfo>();
        foreach (GameFilterOption option in gameOptions)
        {
            if (option.HostGame is not null)
            {
                games.Add(option.HostGame);
                continue;
            }

            if (TryParseGameKeyUuid(option.Key, out Guid uuid))
            {
                games.Add(new HostGameInfo
                {
                    Uuid = uuid,
                    DisplayName = option.DisplayName
                });
            }
        }

        return games;
    }

    private static bool TryParseGameKeyUuid(string? gameKey, out Guid uuid)
    {
        const string prefix = "uuid:";
        if (gameKey is not null &&
            gameKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(gameKey[prefix.Length..], out uuid) &&
            uuid != Guid.Empty)
        {
            return true;
        }

        uuid = Guid.Empty;
        return false;
    }

    private void SwitchToView(string view)
    {
        if (string.Equals(_activeView, view, StringComparison.Ordinal))
        {
            UpdateViewToggleStyles();
            return;
        }

        if (_multiSelectMode)
        {
            ExitSelectionMode(refreshToolbar: false);
        }

        SaveViewScrollOffset(_activeView, _scrollViewer.VerticalOffset);
        if (string.Equals(view, "games", StringComparison.Ordinal))
        {
            ExitMissingFilter(rerender: false);
            _selectedRecordIds.Clear();
            if (_selectedGameKey is not null)
            {
                SetSelectedGameKey(null);
            }

            if (string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal))
            {
                SetMediaFilterSilently("all");
            }

            RefreshFilterLabels();
        }

        _activeView = view;
        ApplyActiveViewHostVisibility();
        UpdateViewToggleStyles();
        long version = ++_renderVersion;
        StackPanel targetHost = GetViewHost(view);
        bool canReuseCachedView = !IsViewDirty(view) && targetHost.Children.Count > 0;
        double targetOffset = canReuseCachedView ? GetViewScrollOffset(view) : 0;
        SavePersistedUiState(targetOffset);
        if (canReuseCachedView)
        {
            RestoreViewScrollOffset(view, targetOffset, version);
            UpdateViewStateAfterRender(view);
            return;
        }

        RebuildView(view, resetScroll: true, 0, version);
    }

    private void EnterSelectionMode()
    {
        if (_multiSelectMode ||
            _isBatchBusy ||
            !string.Equals(_activeView, "grid", StringComparison.Ordinal) ||
            _visibleGridRecords.Count == 0)
        {
            return;
        }

        _multiSelectMode = true;
        _selectedRecordIds.Clear();
        UpdateTileSelectionVisuals();
        RefreshSelectionToolbar();
    }

    private void ExitSelectionMode(bool refreshToolbar = true)
    {
        if (!_multiSelectMode)
        {
            return;
        }

        _multiSelectMode = false;
        _selectedRecordIds.Clear();
        UpdateTileSelectionVisuals();
        if (refreshToolbar)
        {
            RefreshSelectionToolbar();
        }
    }

    private void ToggleSelectAllVisible()
    {
        if (!_multiSelectMode || _isBatchBusy)
        {
            return;
        }

        bool allVisibleSelected = _visibleGridRecords.Count > 0 &&
                                  _visibleGridRecords.All(record => _selectedRecordIds.Contains(record.Id));
        if (allVisibleSelected)
        {
            _selectedRecordIds.Clear();
        }
        else
        {
            foreach (ScreenshotRecord record in _visibleGridRecords)
            {
                _selectedRecordIds.Add(record.Id);
            }
        }

        UpdateTileSelectionVisuals();
        RefreshSelectionToolbar();
    }

    private List<ScreenshotRecord> GetSelectedVisibleRecords()
    {
        if (!_multiSelectMode || _selectedRecordIds.Count == 0)
        {
            return new List<ScreenshotRecord>();
        }

        return _visibleGridRecords
            .Where(record => _selectedRecordIds.Contains(record.Id))
            .ToList();
    }

    private async Task BatchReassignAsync()
    {
        if (_isBatchBusy || _selectedRecordIds.Count == 0 || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<ScreenshotRecord> selected = GetSelectedVisibleRecords();
        if (selected.Count == 0)
        {
            RefreshSelectionToolbar();
            return;
        }

        List<HostGameInfo> games = Plugin.HostApi is { } hostApi
            ? Plugin.Catalog.Extract(hostApi)
            : _games.ToList();
        GamePickResult? picked = await GamePickerDialog.ShowAsync(
            "批量归属到游戏",
            games,
            null,
            allowUnclassified: true,
            ShowDialogGuardedAsync,
            allowAllGames: false);
        if (picked is null || !_isPageLoaded || _disposed)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(selected.Select(static r => r.Id), StringComparer.Ordinal));
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;
        foreach (ScreenshotRecord record in selected)
        {
            try
            {
                (bool ok, string? error) = await archive.ReassignRecordAsync(
                    record.Id,
                    picked.SelectedGame,
                    _settings);
                if (!ok)
                {
                    failed++;
                    firstError ??= error ?? "操作失败";
                    continue;
                }

                string? oldPath = TryGetFullPath(record);
                if (!string.IsNullOrWhiteSpace(oldPath))
                {
                    ThumbnailLoader.InvalidatePath(oldPath);
                }

                ScreenshotRecord? updated = Plugin.Store.LoadIndex()
                    .FirstOrDefault(candidate => string.Equals(candidate.Id, record.Id, StringComparison.Ordinal));
                if (updated is not null)
                {
                    string? newPath = TryGetFullPath(updated);
                    if (!string.IsNullOrWhiteSpace(newPath))
                    {
                        ThumbnailLoader.InvalidatePath(newPath);
                    }
                }

                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                firstError ??= ex.Message;
            }
        }

        if (failed == 0)
        {
            Plugin.SafeLog(InfoBarSeverity.Success, $"批量归属完成：{succeeded} 张 → {picked.DisplayName}");
        }
        else
        {
            Plugin.SafeLog(
                InfoBarSeverity.Warning,
                $"批量归属完成：成功 {succeeded} 张，失败 {failed} 张（{firstError ?? "操作失败"}）");
        }

        _isBatchBusy = false;
        _multiSelectMode = false;
        _selectedRecordIds.Clear();
        CancelRefresh();
        _refreshPending = false;
        if (_isPageLoaded && !_disposed)
        {
            double preservedOffset = _scrollViewer.VerticalOffset;
            ReloadData();
            RenderActiveView(resetScroll: false, scrollOffsetOverride: preservedOffset, scrollAnchor: scrollAnchor);
        }
    }

    private async Task BatchToggleFavoriteAsync()
    {
        if (_isBatchBusy || _selectedRecordIds.Count == 0 || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<ScreenshotRecord> selected = GetSelectedVisibleRecords();
        if (selected.Count == 0)
        {
            RefreshSelectionToolbar();
            return;
        }

        bool targetFavorite = !selected.All(static record => record.IsFavorite);
        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            !targetFavorite && string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal)
                ? new HashSet<string>(selected.Select(static r => r.Id), StringComparer.Ordinal)
                : null);
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;
        foreach (ScreenshotRecord record in selected)
        {
            try
            {
                (bool ok, string? error) = await archive.SetFavoriteAsync(record.Id, targetFavorite);
                if (!ok)
                {
                    failed++;
                    firstError ??= error ?? "操作失败";
                    continue;
                }

                record.IsFavorite = targetFavorite;
                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                firstError ??= ex.Message;
            }
        }

        string favoriteAction = targetFavorite ? "收藏" : "取消收藏";
        if (failed == 0)
        {
            Plugin.SafeLog(InfoBarSeverity.Success, $"已{favoriteAction} {succeeded} 张截图");
        }
        else
        {
            Plugin.SafeLog(
                InfoBarSeverity.Warning,
                $"批量{favoriteAction}完成：成功 {succeeded} 张，失败 {failed} 张（{firstError ?? "操作失败"}）");
        }

        _isBatchBusy = false;
        _multiSelectMode = false;
        _selectedRecordIds.Clear();
        CancelRefresh();
        _refreshPending = false;
        if (_isPageLoaded && !_disposed)
        {
            double preservedOffset = _scrollViewer.VerticalOffset;
            ReloadData();
            RenderActiveView(resetScroll: false, scrollOffsetOverride: preservedOffset, scrollAnchor: scrollAnchor);
        }
    }

    private async Task BatchDeleteAsync()
    {
        if (_isBatchBusy || _selectedRecordIds.Count == 0 || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<ScreenshotRecord> selected = GetSelectedVisibleRecords();
        if (selected.Count == 0)
        {
            RefreshSelectionToolbar();
            return;
        }

        var deleteFileCheck = new CheckBox
        {
            Content = "同时删除磁盘上的图片文件",
            IsChecked = true,
            MinWidth = 0
        };
        var dialogContent = new StackPanel { Spacing = 10 };
        dialogContent.Children.Add(new TextBlock
        {
            Text = $"确定删除已选的 {selected.Count} 张截图吗？此操作无法撤销。",
            TextWrapping = TextWrapping.Wrap
        });
        dialogContent.Children.Add(deleteFileCheck);
        var dialog = new ContentDialog
        {
            Title = "删除已选截图",
            Content = dialogContent,
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        ContentDialogResult result = await ShowDialogGuardedAsync(dialog);
        if (result != ContentDialogResult.Primary || !_isPageLoaded || _disposed)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(selected.Select(static r => r.Id), StringComparer.Ordinal));
        bool deletePhysicalFile = deleteFileCheck.IsChecked == true;
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;
        foreach (ScreenshotRecord record in selected)
        {
            try
            {
                (bool ok, string? error) = await archive.DeleteRecordAsync(
                    record.Id,
                    deletePhysicalFile,
                    _settings);
                if (!ok)
                {
                    failed++;
                    firstError ??= error ?? "操作失败";
                    continue;
                }

                string? oldPath = TryGetFullPath(record);
                if (!string.IsNullOrWhiteSpace(oldPath))
                {
                    ThumbnailLoader.InvalidatePath(oldPath);
                }

                succeeded++;
            }
            catch (Exception ex)
            {
                failed++;
                firstError ??= ex.Message;
            }
        }

        if (failed == 0)
        {
            Plugin.SafeLog(InfoBarSeverity.Success, $"已删除 {succeeded} 张截图");
        }
        else
        {
            Plugin.SafeLog(
                InfoBarSeverity.Warning,
                $"批量删除完成：成功 {succeeded} 张，失败 {failed} 张（{firstError ?? "操作失败"}）");
        }

        _isBatchBusy = false;
        _multiSelectMode = false;
        _selectedRecordIds.Clear();
        CancelRefresh();
        _refreshPending = false;
        if (_isPageLoaded && !_disposed)
        {
            double preservedOffset = _scrollViewer.VerticalOffset;
            ReloadData();
            RenderActiveView(resetScroll: false, scrollOffsetOverride: preservedOffset, scrollAnchor: scrollAnchor);
        }
    }

    private async Task BatchRestoreToSourceAsync()
    {
        if (_isBatchBusy || _selectedRecordIds.Count == 0 || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<ScreenshotRecord> selected = GetSelectedVisibleRecords();
        if (selected.Count == 0)
        {
            RefreshSelectionToolbar();
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "移回原目录",
            Content = new TextBlock
            {
                Text = $"确定将已选的 {selected.Count} 张截图移回原截图目录吗？移回后将从相册移除，并自动加入截图整理的忽略名单。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "移回原目录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        ContentDialogResult result = await ShowDialogGuardedAsync(dialog);
        if (result != ContentDialogResult.Primary || !_isPageLoaded || _disposed)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(selected.Select(static r => r.Id), StringComparer.Ordinal));
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;
        try
        {
            foreach (ScreenshotRecord record in selected)
            {
                try
                {
                    string? oldPath = TryGetFullPath(record);
                    (bool restored, _, string? error) = await archive.RestoreRecordToSourceAsync(
                        record.Id,
                        _settings,
                        addToIgnoredHistory: true);
                    if (!restored)
                    {
                        failed++;
                        firstError ??= error ?? "操作失败";
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(oldPath))
                    {
                        ThumbnailLoader.InvalidatePath(oldPath);
                    }

                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstError ??= ex.Message;
                }
            }

            if (failed == 0)
            {
                ShowPageStatus($"已移回原目录 {succeeded} 张");
                Plugin.SafeLog(InfoBarSeverity.Success, $"已批量移回原目录：{succeeded} 张截图");
            }
            else
            {
                string message = $"批量移回原目录完成：成功 {succeeded} 张，失败 {failed} 张（{firstError ?? "操作失败"}）";
                ShowPageStatus(message, isError: succeeded == 0);
                Plugin.SafeLog(InfoBarSeverity.Warning, message);
            }
        }
        finally
        {
            _isBatchBusy = false;
            _multiSelectMode = false;
            _selectedRecordIds.Clear();
            CancelRefresh();
            _refreshPending = false;
            if (_isPageLoaded && !_disposed)
            {
                double preservedOffset = _scrollViewer.VerticalOffset;
                ReloadData();
                RenderActiveView(resetScroll: false, scrollOffsetOverride: preservedOffset, scrollAnchor: scrollAnchor);
            }
        }
    }

    private void RenderActiveView(
        bool resetScroll,
        double? scrollOffsetOverride = null,
        GridScrollAnchor? scrollAnchor = null)
    {
        RenderActiveViewCore(resetScroll, scrollOffsetOverride, scrollAnchor, allowBeforeLoaded: false);
    }

    private void RenderActiveViewCore(
        bool resetScroll,
        double? scrollOffsetOverride,
        GridScrollAnchor? scrollAnchor,
        bool allowBeforeLoaded)
    {
        if ((!_isPageLoaded && !allowBeforeLoaded) || _disposed)
        {
            return;
        }

        string view = string.Equals(_activeView, "games", StringComparison.Ordinal) ? "games" : "grid";
        _activeView = view;
        ApplyActiveViewHostVisibility();
        long version = ++_renderVersion;
        double offset = resetScroll ? 0 : scrollOffsetOverride ?? _scrollViewer.VerticalOffset;
        GridScrollAnchor? effectiveAnchor = !resetScroll && string.Equals(view, "grid", StringComparison.Ordinal)
            ? scrollAnchor
            : null;
        SaveViewScrollOffset(view, offset);
        StackPanel host = GetViewHost(view);
        if (IsViewDirty(view) || host.Children.Count == 0)
        {
            RebuildView(view, resetScroll, offset, version, effectiveAnchor);
            return;
        }

        if (_isPageLoaded && (resetScroll || scrollOffsetOverride.HasValue || effectiveAnchor is not null))
        {
            RestoreViewScrollOffset(view, offset, version, effectiveAnchor);
        }

        UpdateViewStateAfterRender(view);
    }

    private void RebuildView(
        string view,
        bool resetScroll,
        double offset,
        long version,
        GridScrollAnchor? scrollAnchor = null)
    {
        ApplyActiveViewHostVisibility();
        double targetOffset = resetScroll ? 0 : offset;
        if (string.Equals(view, "games", StringComparison.Ordinal))
        {
            ResetGamesViewLoads();
            RenderGamesOverview();
        }
        else
        {
            ResetGridViewLoads();
            RenderGrid(targetOffset, scrollAnchor);
        }

        SetViewDirty(view, false);
        if (_isPageLoaded)
        {
            RestoreViewScrollOffset(view, targetOffset, version, scrollAnchor);
        }

        UpdateViewStateAfterRender(view);
    }

    private void UpdateViewStateAfterRender(string view)
    {
        if (_multiSelectMode && string.Equals(view, "grid", StringComparison.Ordinal))
        {
            PruneSelectionToVisibleGrid();
            UpdateTileSelectionVisuals();
        }
        else
        {
            bool hadSelection = _selectedRecordIds.Count > 0;
            _selectedRecordIds.Clear();
            if (hadSelection)
            {
                UpdateTileSelectionVisuals();
            }
        }

        RefreshFilterLabels();
        RefreshSelectionToolbar();
        if (_isPageLoaded)
        {
            GetLazyLoader(view).Kick();
        }
    }

    private void MarkAllViewsDirty()
    {
        _gridDirty = true;
        _gamesDirty = true;
    }

    private void SetSelectedGameKey(string? gameKey)
    {
        if (string.Equals(_selectedGameKey, gameKey, StringComparison.Ordinal))
        {
            return;
        }

        _selectedGameKey = gameKey;
        _gridDirty = true;
    }

    private void ApplyActiveViewHostVisibility()
    {
        bool gamesActive = string.Equals(_activeView, "games", StringComparison.Ordinal);
        _gridViewHost.Visibility = gamesActive ? Visibility.Collapsed : Visibility.Visible;
        _gamesViewHost.Visibility = gamesActive ? Visibility.Visible : Visibility.Collapsed;
    }

    private StackPanel GetViewHost(string view) =>
        string.Equals(view, "games", StringComparison.Ordinal) ? _gamesViewHost : _gridViewHost;

    private ViewportLazyLoader GetLazyLoader(string view) =>
        string.Equals(view, "games", StringComparison.Ordinal) ? _gamesLazyLoader : _gridLazyLoader;

    private bool IsViewDirty(string view) =>
        string.Equals(view, "games", StringComparison.Ordinal) ? _gamesDirty : _gridDirty;

    private void SetViewDirty(string view, bool dirty)
    {
        if (string.Equals(view, "games", StringComparison.Ordinal))
        {
            _gamesDirty = dirty;
        }
        else
        {
            _gridDirty = dirty;
        }
    }

    private double GetViewScrollOffset(string view) =>
        string.Equals(view, "games", StringComparison.Ordinal) ? _gamesScrollOffset : _gridScrollOffset;

    private void SaveViewScrollOffset(string view, double offset)
    {
        if (double.IsNaN(offset) || offset < 0)
        {
            return;
        }

        if (string.Equals(view, "games", StringComparison.Ordinal))
        {
            _gamesScrollOffset = offset;
        }
        else
        {
            _gridScrollOffset = offset;
        }
    }

    private GridScrollAnchor? CaptureGridScrollAnchor(ISet<string>? excludedRecordIds = null)
    {
        if (!string.Equals(_activeView, "grid", StringComparison.Ordinal) || _tileRefs.Count == 0)
        {
            return null;
        }

        double currentOffset = _scrollViewer.VerticalOffset;
        if (!double.IsFinite(currentOffset) || currentOffset <= 0)
        {
            return null;
        }

        double viewportHeight = _scrollViewer.ViewportHeight;
        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            viewportHeight = _scrollViewer.ActualHeight;
        }

        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            return null;
        }

        TileRef? bestVisible = null;
        double bestVisibleTop = double.PositiveInfinity;
        TileRef? firstBelow = null;
        double firstBelowTop = double.PositiveInfinity;
        TileRef? lastAbove = null;
        double lastAboveBottom = double.NegativeInfinity;

        foreach (TileRef tile in _tileRefs)
        {
            if (excludedRecordIds is not null && excludedRecordIds.Contains(tile.RecordId))
            {
                continue;
            }

            double top;
            double height;
            try
            {
                GeneralTransform transform = tile.Container.TransformToVisual(_scrollViewer);
                Windows.Foundation.Point origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                top = origin.Y;
                height = tile.Container.ActualHeight;
            }
            catch
            {
                continue;
            }

            if (!double.IsFinite(top) || !double.IsFinite(height) || height <= 0)
            {
                continue;
            }

            double bottom = top + height;
            if (bottom > 0 && top < viewportHeight)
            {
                if (top < bestVisibleTop)
                {
                    bestVisible = tile;
                    bestVisibleTop = top;
                }
            }
            else if (top >= viewportHeight)
            {
                if (top < firstBelowTop)
                {
                    firstBelow = tile;
                    firstBelowTop = top;
                }
            }
            else if (bottom <= 0)
            {
                if (bottom > lastAboveBottom)
                {
                    lastAbove = tile;
                    lastAboveBottom = bottom;
                }
            }
        }

        if (bestVisible is not null)
        {
            return new GridScrollAnchor(bestVisible.RecordId, bestVisibleTop, currentOffset);
        }

        if (firstBelow is not null)
        {
            return new GridScrollAnchor(firstBelow.RecordId, 12d, currentOffset);
        }

        if (lastAbove is not null)
        {
            return new GridScrollAnchor(lastAbove.RecordId, 12d, currentOffset);
        }

        return null;
    }

    private List<GridScrollAnchor>? CaptureVisibleGridAnchors()
    {
        if (!string.Equals(_activeView, "grid", StringComparison.Ordinal) || _tileRefs.Count == 0)
        {
            return null;
        }

        double currentOffset = _scrollViewer.VerticalOffset;
        if (!double.IsFinite(currentOffset) || currentOffset <= 0)
        {
            return null;
        }

        double viewportHeight = _scrollViewer.ViewportHeight;
        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            viewportHeight = _scrollViewer.ActualHeight;
        }

        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            return null;
        }

        var visible = new List<(GridScrollAnchor Anchor, double Top)>();
        TileRef? firstBelow = null;
        double firstBelowTop = double.PositiveInfinity;
        TileRef? lastAbove = null;
        double lastAboveBottom = double.NegativeInfinity;

        foreach (TileRef tile in _tileRefs)
        {
            double top;
            double height;
            try
            {
                GeneralTransform transform = tile.Container.TransformToVisual(_scrollViewer);
                Windows.Foundation.Point origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                top = origin.Y;
                height = tile.Container.ActualHeight;
            }
            catch
            {
                continue;
            }

            if (!double.IsFinite(top) || !double.IsFinite(height) || height <= 0)
            {
                continue;
            }

            double bottom = top + height;
            if (bottom > 0 && top < viewportHeight)
            {
                visible.Add((new GridScrollAnchor(tile.RecordId, top, currentOffset), top));
            }
            else if (top >= viewportHeight)
            {
                if (top < firstBelowTop)
                {
                    firstBelow = tile;
                    firstBelowTop = top;
                }
            }
            else if (bottom <= 0)
            {
                if (bottom > lastAboveBottom)
                {
                    lastAbove = tile;
                    lastAboveBottom = bottom;
                }
            }
        }

        visible.Sort(static (left, right) => left.Top.CompareTo(right.Top));
        var anchors = new List<GridScrollAnchor>(visible.Count + 2);
        foreach ((GridScrollAnchor anchor, _) in visible)
        {
            anchors.Add(anchor);
        }

        if (firstBelow is not null)
        {
            anchors.Add(new GridScrollAnchor(firstBelow.RecordId, 12d, currentOffset));
        }

        if (lastAbove is not null)
        {
            anchors.Add(new GridScrollAnchor(lastAbove.RecordId, 12d, currentOffset));
        }

        return anchors.Count > 0 ? anchors : null;
    }

    private GridScrollAnchor? ResolveSurvivingGridAnchor(List<GridScrollAnchor>? candidates)
    {
        if (candidates is null || candidates.Count == 0 || !string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            return null;
        }

        List<ScreenshotRecord> visible = GetFilteredRecords(applyGameFilter: true);
        if (visible.Count == 0)
        {
            return null;
        }

        var survivingIds = new HashSet<string>(visible.Select(static r => r.Id), StringComparer.Ordinal);
        foreach (GridScrollAnchor candidate in candidates)
        {
            if (survivingIds.Contains(candidate.RecordId))
            {
                return candidate;
            }
        }

        return null;
    }

    private bool TryComputeAnchoredOffset(GridScrollAnchor anchor, out double anchoredOffset)
    {
        anchoredOffset = 0;
        TileRef? tile = _tileRefs.FirstOrDefault(candidate =>
            string.Equals(candidate.RecordId, anchor.RecordId, StringComparison.Ordinal));
        if (tile is null)
        {
            return false;
        }

        try
        {
            _scrollViewer.UpdateLayout();
            GeneralTransform transform = tile.Container.TransformToVisual(_scrollViewer);
            Windows.Foundation.Point origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            if (!double.IsFinite(origin.Y))
            {
                return false;
            }

            double currentOffset = double.IsFinite(_scrollViewer.VerticalOffset) ? _scrollViewer.VerticalOffset : 0;
            double desired = currentOffset + origin.Y - anchor.ViewportY;
            anchoredOffset = double.IsFinite(desired) && desired > 0 ? desired : 0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RestoreViewScrollOffset(
        string view,
        double offset,
        long version,
        GridScrollAnchor? scrollAnchor = null)
    {
        double targetOffset = double.IsFinite(offset) && offset > 0 ? offset : 0;
        SaveViewScrollOffset(view, targetOffset);
        DispatcherQueue? dispatcher = DispatcherQueue;
        if (scrollAnchor is null && targetOffset <= 0)
        {
            _scrollViewer.ChangeView(null, 0, null, true);
            dispatcher?.TryEnqueue(DispatcherQueuePriority.Normal, () =>
            {
                if (!_isPageLoaded ||
                    _disposed ||
                    version != _renderVersion ||
                    !string.Equals(_activeView, view, StringComparison.Ordinal))
                {
                    return;
                }

                _scrollViewer.ChangeView(null, 0, null, true);
                GetLazyLoader(view).Kick();
            });
            return;
        }

        void ApplyScroll()
        {
            if (!_isPageLoaded ||
                _disposed ||
                version != _renderVersion ||
                !string.Equals(_activeView, view, StringComparison.Ordinal))
            {
                return;
            }

            double desiredOffset = targetOffset;
            if (scrollAnchor is not null &&
                string.Equals(view, "grid", StringComparison.Ordinal) &&
                TryComputeAnchoredOffset(scrollAnchor, out double anchoredOffset))
            {
                desiredOffset = anchoredOffset;
            }
            else if (desiredOffset > 0 && _scrollViewer.ScrollableHeight < desiredOffset)
            {
                try
                {
                    _scrollViewer.UpdateLayout();
                }
                catch
                {
                }
            }

            double scrollableHeight = _scrollViewer.ScrollableHeight;
            double clamped = double.IsFinite(scrollableHeight) && scrollableHeight > 0
                ? Math.Min(desiredOffset, scrollableHeight)
                : 0;
            _scrollViewer.ChangeView(null, clamped, null, true);
            SaveViewScrollOffset(view, clamped);
            GetLazyLoader(view).Kick();
        }

        if ((scrollAnchor is not null || targetOffset > 0) && _isPageLoaded)
        {
            ApplyScroll();
        }

        if (dispatcher is null)
        {
            return;
        }

        if (scrollAnchor is not null ||
            _scrollViewer.ScrollableHeight < targetOffset ||
            Math.Abs(_scrollViewer.VerticalOffset - targetOffset) > 1)
        {
            dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, ApplyScroll);
            dispatcher.TryEnqueue(DispatcherQueuePriority.Low, ApplyScroll);
        }
    }

    private bool HasActiveViewContent() => GetViewHost(_activeView).Children.Count > 0;

    private List<ScreenshotRecord> GetFilteredRecords(bool applyGameFilter)
    {
        IEnumerable<ScreenshotRecord> scoped = _records;
        if (_onlyMissingFilter)
        {
            scoped = scoped.Where(record => _missingRecordIds.Contains(record.Id));
            return scoped.Where(MatchesSearch).ToList();
        }

        if (string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal))
        {
            scoped = scoped.Where(static record => record.IsFavorite);
        }
        else if (string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal))
        {
            scoped = scoped.Where(IsUnclassified);
        }

        if (applyGameFilter && _selectedGameKey is not null)
        {
            string selectedKey = _selectedGameKey;
            scoped = scoped.Where(record =>
                !IsUnclassified(record) &&
                string.Equals(GetGameGroupKey(record), selectedKey, StringComparison.Ordinal));
        }

        return scoped.Where(MatchesSearch).ToList();
    }

    private void RenderGrid(double targetScrollOffset = 0, GridScrollAnchor? scrollAnchor = null)
    {
        const int defaultInitialTileCount = 20;
        const int tileBatchSize = 24;

        _gridViewHost.Children.Clear();
        _tileRefs.Clear();
        _visibleGridRecords.Clear();
        _gridBatchIncomplete = false;
        long gridBuildVersion = ++_gridRenderVersion;

        if (_records.Count == 0)
        {
            _gridViewHost.Children.Add(BuildEmptyAlbumState());
            return;
        }

        List<ScreenshotRecord> visible = GetFilteredRecords(applyGameFilter: true);
        _visibleGridRecords = visible;
        if (visible.Count == 0)
        {
            _gridViewHost.Children.Add(string.IsNullOrWhiteSpace(_searchText)
                ? BuildFilteredEmptyState()
                : BuildSearchEmptyState());
            return;
        }

        GridTilePalette palette = CreateGridTilePalette();
        var grid = new ResponsiveGridPanel
        {
            MinColumns = 3,
            MaxColumns = 5,
            MinItemWidth = 260,
            ColumnSpacing = 12,
            RowSpacing = 12,
            ItemAspectRatio = 16d / 9d
        };

        int initialTileCount = defaultInitialTileCount;
        if (targetScrollOffset > 0)
        {
            double viewportHeight = _scrollViewer.ViewportHeight > 0
                ? _scrollViewer.ViewportHeight
                : (_scrollViewer.ActualHeight > 0 ? _scrollViewer.ActualHeight : 800);
            int estimatedRows = (int)Math.Ceiling((targetScrollOffset + viewportHeight + 480) / 150d);
            initialTileCount = Math.Clamp(
                estimatedRows * 5,
                Math.Min(defaultInitialTileCount, visible.Count),
                visible.Count);
        }

        if (scrollAnchor is not null)
        {
            int anchorIndex = visible.FindIndex(r =>
                string.Equals(r.Id, scrollAnchor.RecordId, StringComparison.Ordinal));
            if (anchorIndex >= 0)
            {
                initialTileCount = Math.Max(
                    initialTileCount,
                    Math.Min(visible.Count, anchorIndex + 20));
            }
        }

        int nextIndex = Math.Min(initialTileCount, visible.Count);
        for (int index = 0; index < nextIndex; index++)
        {
            grid.Children.Add(BuildScreenshotTile(visible, index, palette));
        }

        _gridViewHost.Children.Add(grid);

        if (nextIndex >= visible.Count)
        {
            return;
        }

        _gridDirty = false;
        _gridBatchIncomplete = true;
        void AppendGridBatch()
        {
            if (_disposed || gridBuildVersion != _gridRenderVersion || _gridDirty || (_hasLoadedOnce && !_isPageLoaded))
            {
                return;
            }

            int endIndex = Math.Min(nextIndex + tileBatchSize, visible.Count);
            for (; nextIndex < endIndex; nextIndex++)
            {
                grid.Children.Add(BuildScreenshotTile(visible, nextIndex, palette));
            }

            if (_isPageLoaded)
            {
                _gridLazyLoader.Kick();
            }

            if (nextIndex < visible.Count)
            {
                ScheduleGridBatch();
            }
            else
            {
                _gridBatchIncomplete = false;
            }
        }

        void ScheduleGridBatch()
        {
            DispatcherQueue? dispatcher = DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dispatcher is null || !dispatcher.TryEnqueue(DispatcherQueuePriority.Low, AppendGridBatch))
            {
                AppendGridBatch();
            }
        }

        ScheduleGridBatch();
    }

    private void RenderGamesOverview()
    {
        const int initialGameCount = 12;
        const int gameBatchSize = 12;

        _gamesViewHost.Children.Clear();
        _gamesBatchIncomplete = false;
        long gamesBuildVersion = ++_gamesRenderVersion;
        if (_records.Count == 0)
        {
            _gamesViewHost.Children.Add(BuildEmptyAlbumState());
            return;
        }

        List<ScreenshotRecord> scoped = GetFilteredRecords(applyGameFilter: false);
        List<IGrouping<string, ScreenshotRecord>> groups = scoped
            .Where(static record => !IsUnclassified(record))
            .GroupBy(GetGameGroupKey)
            .OrderByDescending(static group => group.Max(record => record.CapturedAt))
            .ToList();
        if (groups.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(_searchText))
            {
                _gamesViewHost.Children.Add(BuildSearchEmptyState());
            }
            else if (string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal))
            {
                _gamesViewHost.Children.Add(BuildEmptyState(
                    "\uE734",
                    "还没有收藏的截图",
                    "在灯箱中点击“收藏”，值得回味的画面就会出现在这里。",
                    new EmptyAction("查看全部截图", null, true, ResetFiltersAndShowAll)));
            }
            else
            {
                int unclassifiedCount = _records.Count(IsUnclassified);
                _gamesViewHost.Children.Add(BuildEmptyState(
                    "\uE7FC",
                    "还没有已归属游戏的截图",
                    unclassifiedCount > 0
                        ? $"当前有 {unclassifiedCount} 张截图等待归类，可在截图网格中筛选“待归类”并批量归属。"
                        : "扫描并整理截图后，已归属游戏的截图会按作品显示在这里。",
                    new EmptyAction("查看待归类截图", null, true, ShowUnclassifiedGrid),
                    new EmptyAction("截图整理", "\uE81C", false, OpenHistoryOrganizer)));
            }

            return;
        }

        var grid = new ResponsiveGridPanel
        {
            MinColumns = 2,
            MaxColumns = 6,
            MinItemWidth = 150,
            ColumnSpacing = 14,
            RowSpacing = 16
        };
        int nextIndex = Math.Min(initialGameCount, groups.Count);
        for (int index = 0; index < nextIndex; index++)
        {
            grid.Children.Add(BuildGameCard(groups[index]));
        }

        _gamesViewHost.Children.Add(grid);
        if (nextIndex >= groups.Count)
        {
            return;
        }

        _gamesBatchIncomplete = true;
        void AppendGameBatch()
        {
            if (_disposed || gamesBuildVersion != _gamesRenderVersion || (_hasLoadedOnce && !_isPageLoaded))
            {
                return;
            }

            int endIndex = Math.Min(nextIndex + gameBatchSize, groups.Count);
            for (; nextIndex < endIndex; nextIndex++)
            {
                grid.Children.Add(BuildGameCard(groups[nextIndex]));
            }

            if (_isPageLoaded)
            {
                _gamesLazyLoader.Kick();
            }

            if (nextIndex < groups.Count)
            {
                ScheduleGameBatch();
            }
            else
            {
                _gamesBatchIncomplete = false;
            }
        }

        void ScheduleGameBatch()
        {
            DispatcherQueue? dispatcher = DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dispatcher is null || !dispatcher.TryEnqueue(DispatcherQueuePriority.Low, AppendGameBatch))
            {
                AppendGameBatch();
            }
        }

        ScheduleGameBatch();
    }

    private static GridTilePalette CreateGridTilePalette()
    {
        bool lightTheme = AlbumTheme.CurrentTheme == ElementTheme.Light;
        return new GridTilePalette(
            Surface: AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            Stroke: AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            HoverStroke: AlbumTheme.AccentBrushWithOpacity(0.65),
            Muted: AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            AccentFill: AlbumTheme.GetBrush(null, AlbumTheme.AccentFill),
            TextOnAccent: AlbumTheme.GetBrush(null, AlbumTheme.TextOnAccent),
            ControlStrongStroke: AlbumTheme.GetBrush(null, AlbumTheme.ControlStrongStroke),
            HoverBackdrop: new SolidColorBrush(lightTheme
                ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xE4, 0x1C, 0x21, 0x2B)),
            HoverBorder: new SolidColorBrush(lightTheme
                ? Color.FromArgb(0x1A, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)));
    }

    private FrameworkElement BuildScreenshotTile(
        IReadOnlyList<ScreenshotRecord> contextRecords,
        int index,
        GridTilePalette palette)
    {
        ScreenshotRecord record = contextRecords[index];
        bool selected = _multiSelectMode && _selectedRecordIds.Contains(record.Id);
        string? fullPath = TryGetFullPath(record);
        BitmapImage? cachedBitmap = null;
        bool hasCachedThumb = !string.IsNullOrWhiteSpace(fullPath) &&
                              ThumbnailLoader.TryGetCachedFast(fullPath!, 720, out cachedBitmap) &&
                              cachedBitmap is not null;

        var image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Visible
        };

        var layers = new Grid
        {
            Background = hasCachedThumb ? TileLetterboxBrush : palette.Surface,
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius)
        };

        FontIcon? placeholder = null;
        if (hasCachedThumb)
        {
            image.Source = cachedBitmap;
        }
        else
        {
            placeholder = new FontIcon
            {
                Glyph = "\uE7FC",
                FontSize = 22,
                Foreground = palette.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            layers.Children.Add(placeholder);
        }

        layers.Children.Add(image);

        if (record.IsFavorite)
        {
            layers.Children.Add(CreateFavoriteStarBadge());
        }

        var selectionBorder = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            Background = palette.Surface,
            BorderThickness = new Thickness(1),
            BorderBrush = palette.Stroke,
            Child = layers
        };

        var overlay = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        overlay.Children.Add(selectionBorder);

        var tileRef = new TileRef(record.Id, overlay, overlay);
        if (_multiSelectMode)
        {
            EnsureTileSelectionVisuals(tileRef, palette);
            tileRef.Indicator!.Visibility = Visibility.Visible;
            ApplyTileSelectionVisual(tileRef.SelectionRing!, tileRef.Indicator!, tileRef.Check!, selected, palette);
        }

        _tileRefs.Add(tileRef);

        overlay.ContextRequested += (_, args) =>
        {
            if (_isBatchBusy)
            {
                args.Handled = true;
                return;
            }

            var flyout = new MenuFlyout();
            if (_multiSelectMode && _selectedRecordIds.Contains(record.Id))
            {
                List<ScreenshotRecord> selectedBatch = GetSelectedVisibleRecords();
                if (selectedBatch.Count > 0)
                {
                    PopulateBatchScreenshotContextFlyout(flyout, selectedBatch);
                }
                else
                {
                    PopulateScreenshotContextFlyout(flyout, contextRecords, index, record);
                }
            }
            else
            {
                PopulateScreenshotContextFlyout(flyout, contextRecords, index, record);
            }

            var options = new FlyoutShowOptions();
            if (args.TryGetPosition(overlay, out Windows.Foundation.Point pt))
            {
                options.Position = pt;
            }

            flyout.ShowAt(overlay, options);
            args.Handled = true;
        };

        overlay.Tapped += (_, _) =>
        {
            if (_multiSelectMode)
            {
                if (!_selectedRecordIds.Add(record.Id))
                {
                    _selectedRecordIds.Remove(record.Id);
                }

                bool nextSelected = _selectedRecordIds.Contains(record.Id);
                EnsureTileSelectionVisuals(tileRef, palette);
                tileRef.Indicator!.Visibility = Visibility.Visible;
                ApplyTileSelectionVisual(tileRef.SelectionRing!, tileRef.Indicator!, tileRef.Check!, nextSelected, palette);
                RefreshSelectionToolbar();
                return;
            }

            if (!_isBatchBusy)
            {
                _ = OpenLightboxAsync(contextRecords, index);
            }
        };

        Border? hoverCard = null;
        bool coverLoadRequested = false;
        overlay.PointerEntered += (_, _) =>
        {
            if (hoverCard is null)
            {
                HostGameInfo? game = ResolveGameInfo(record);
                string? hoverCoverPath = game?.CoverImagePath;

                var coverPlaceholder = new FontIcon
                {
                    Glyph = "\uE7FC",
                    FontSize = 10,
                    Foreground = palette.Muted,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var coverImage = new Image
                {
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.UniformToFill,
                    Visibility = Visibility.Visible
                };
                var coverHost = new Grid
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
                    Background = palette.Surface
                };
                coverHost.Children.Add(coverPlaceholder);
                coverHost.Children.Add(coverImage);
                var coverBorder = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
                    BorderBrush = palette.Stroke,
                    BorderThickness = new Thickness(1),
                    Child = coverHost,
                    IsHitTestVisible = false
                };

                var hoverName = new TextBlock
                {
                    Text = ResolveGameName(record),
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var hoverTopRow = new Grid { ColumnSpacing = 6 };
                hoverTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                hoverTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(coverBorder, 0);
                Grid.SetColumn(hoverName, 1);
                hoverTopRow.Children.Add(coverBorder);
                hoverTopRow.Children.Add(hoverName);

                var hoverStack = new StackPanel { Spacing = 2 };
                hoverStack.Children.Add(hoverTopRow);
                hoverStack.Children.Add(new TextBlock
                {
                    Text = "截图",
                    FontSize = 11,
                    Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
                    TextWrapping = TextWrapping.NoWrap
                });
                hoverStack.Children.Add(new TextBlock
                {
                    Text = AlbumTheme.FormatRelativeTime(record.CapturedAt),
                    FontSize = 11,
                    Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
                    TextWrapping = TextWrapping.NoWrap
                });

                hoverCard = new Border
                {
                    Background = palette.HoverBackdrop,
                    BorderBrush = palette.HoverBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
                    Padding = new Thickness(10, 8, 12, 8),
                    Margin = new Thickness(10, 0, 10, 10),
                    MaxWidth = 220,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Visibility = Visibility.Visible,
                    IsHitTestVisible = false,
                    Child = hoverStack
                };
                layers.Children.Add(hoverCard);

                if (!coverLoadRequested && !string.IsNullOrWhiteSpace(hoverCoverPath))
                {
                    coverLoadRequested = true;
                    _ = LoadHoverCoverAsync(
                        coverImage,
                        coverPlaceholder,
                        hoverCoverPath!,
                        _gridViewCts?.Token ?? CancellationToken.None);
                }
            }
            else
            {
                hoverCard.Visibility = Visibility.Visible;
            }

            bool isSelected = _multiSelectMode && _selectedRecordIds.Contains(record.Id);
            if (!isSelected)
            {
                selectionBorder.BorderBrush = palette.HoverStroke;
            }
        };
        overlay.PointerExited += (_, _) =>
        {
            if (hoverCard is not null)
            {
                hoverCard.Visibility = Visibility.Collapsed;
            }

            selectionBorder.BorderBrush = palette.Stroke;
        };

        void ShowTileLoadError(ThumbnailLoadStatus status)
        {
            if (_disposed)
            {
                return;
            }

            layers.Background = palette.Surface;
            if (placeholder is not null)
            {
                placeholder.Visibility = Visibility.Collapsed;
            }

            image.Visibility = Visibility.Collapsed;
            if (layers.Tag is bool hasErrorState && hasErrorState)
            {
                return;
            }

            layers.Tag = true;
            bool isMissing = status == ThumbnailLoadStatus.Missing;
            bool isLight = AlbumTheme.CurrentTheme == ElementTheme.Light;
            var iconBrush = new SolidColorBrush(isMissing
                ? (isLight ? Color.FromArgb(255, 180, 106, 0) : Color.FromArgb(255, 245, 184, 77))
                : (isLight ? Color.FromArgb(255, 185, 28, 28) : Color.FromArgb(255, 248, 113, 113)));
            var errorStack = new StackPanel
            {
                Spacing = 5,
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            errorStack.Children.Add(new FontIcon
            {
                Glyph = isMissing ? "\uE7BA" : "\uE783",
                FontSize = 22,
                Foreground = iconBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            errorStack.Children.Add(new TextBlock
            {
                Text = isMissing ? "图片文件已丢失" : "图片文件已损坏",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap
            });
            errorStack.Children.Add(new TextBlock
            {
                Text = isMissing ? "右键可删除失效记录" : "无法解码此图片",
                FontSize = 11,
                Foreground = palette.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap
            });

            int hoverIndex = hoverCard is not null ? layers.Children.IndexOf(hoverCard) : -1;
            if (hoverIndex >= 0)
            {
                layers.Children.Insert(hoverIndex, errorStack);
            }
            else
            {
                layers.Children.Add(errorStack);
            }
        }

        if (string.IsNullOrWhiteSpace(fullPath))
        {
            ShowTileLoadError(ThumbnailLoadStatus.Missing);
        }
        else if (!hasCachedThumb)
        {
            _gridLazyLoader.Register(
                overlay,
                image,
                placeholder!,
                fullPath!,
                720,
                ShowTileLoadError,
                () => layers.Background = TileLetterboxBrush);
        }

        return overlay;
    }

    private static async Task LoadHoverCoverAsync(
        Image image,
        FontIcon placeholder,
        string path,
        CancellationToken ct)
    {
        try
        {
            var bitmap = await ThumbnailLoader.LoadAsync(path, 48, ct);
            if (ct.IsCancellationRequested || bitmap is null)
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

    private FrameworkElement BuildGameCard(IGrouping<string, ScreenshotRecord> group)
    {
        List<ScreenshotRecord> records = group
            .OrderByDescending(static record => record.CapturedAt)
            .ToList();
        ScreenshotRecord latest = records[0];
        string displayName = ResolveGameName(latest);
        HostGameInfo? game = ResolveGameInfo(latest);
        string? coverPath = ResolveGameCoverPath(latest, game);

        var placeholder = new FontIcon
        {
            Glyph = "\uE7FC",
            FontSize = 28,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Visible
        };
        var coverLayers = new Grid
        {
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius)
        };
        coverLayers.Children.Add(placeholder);
        coverLayers.Children.Add(coverImage);
        var hero = new AspectRatioPanel { AspectRatio = 3d / 4d };
        hero.Children.Add(coverLayers);
        var coverBorder = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            Background = AlbumTheme.GetBrush(null, AlbumTheme.Surface),
            Child = hero
        };

        TextBlock nameBlock = new()
        {
            Text = displayName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Border countPill = AlbumTheme.Pill($"{records.Count} 张");
        TextBlock latestLabel = AlbumTheme.Line(
            AlbumTheme.FormatRelativeTime(latest.CapturedAt),
            11,
            AlbumTheme.Muted);
        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaRow.Children.Add(countPill);
        metaRow.Children.Add(latestLabel);

        var footer = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(10, 8, 10, 10)
        };
        footer.Children.Add(nameBlock);
        footer.Children.Add(metaRow);

        var cardContent = new StackPanel();
        cardContent.Children.Add(coverBorder);
        cardContent.Children.Add(footer);

        var cardBorder = new Border
        {
            Background = AlbumTheme.GetBrush(null, AlbumTheme.CardBackground),
            BorderBrush = AlbumTheme.GetBrush(null, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            Child = cardContent
        };
        Brush normalStroke = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        Brush hoverStroke = AlbumTheme.AccentBrushWithOpacity(0.65);
        cardBorder.PointerEntered += (_, _) => cardBorder.BorderBrush = hoverStroke;
        cardBorder.PointerExited += (_, _) => cardBorder.BorderBrush = normalStroke;

        var openButton = new Button
        {
            Content = cardBorder,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        AlbumTheme.BareButton(openButton, AlbumTheme.CardCornerRadius);
        openButton.Click += (_, _) => OpenGameGroup(group.Key);
        ToolTipService.SetToolTip(openButton, $"{displayName}\n共 {records.Count} 张截图，点击筛选并查看");

        var holder = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        openButton.ContextFlyout = BuildGameCardContextFlyout(group.Key, records, game);
        holder.Children.Add(openButton);
        if (game is not null)
        {
            Button detailButton = AlbumTheme.IconButton("\uE8A7", "在 PotatoVN 中查看游戏详情", 30);
            detailButton.HorizontalAlignment = HorizontalAlignment.Right;
            detailButton.VerticalAlignment = VerticalAlignment.Top;
            detailButton.Margin = new Thickness(0, 8, 8, 0);
            detailButton.Background = new SolidColorBrush(Color.FromArgb(160, 10, 12, 16));
            detailButton.Foreground = WhiteBrush;
            detailButton.Click += (_, _) => OpenGameDetail(game.Uuid);
            holder.Children.Add(detailButton);
        }

        if (!string.IsNullOrWhiteSpace(coverPath))
        {
            if (ThumbnailLoader.TryGetCachedFast(coverPath, 360, out BitmapImage? cached))
            {
                coverImage.Source = cached;
                placeholder.Visibility = Visibility.Collapsed;
            }
            else
            {
                _gamesLazyLoader.Register(coverBorder, coverImage, placeholder, coverPath!, 360);
            }
        }

        return holder;
    }

    private void OpenGameGroup(string gameKey)
    {
        if (_isBatchBusy)
        {
            return;
        }

        SetSelectedGameKey(gameKey);
        if (string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal))
        {
            SetMediaFilterSilently("all");
        }

        _selectedRecordIds.Clear();
        RefreshFilterLabels();
        if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            RenderActiveView(resetScroll: true);
        }
        else
        {
            SwitchToView("grid");
        }
    }

    private void PopulateBatchScreenshotContextFlyout(
        MenuFlyout flyout,
        IReadOnlyList<ScreenshotRecord> selected)
    {
        bool allFavorited = selected.All(static item => item.IsFavorite);
        flyout.Items.Add(CreateContextMenuItem(
            "修改归属…",
            "\uE8EC",
            () => _ = BatchReassignAsync()));
        flyout.Items.Add(CreateContextMenuItem(
            allFavorited ? "取消收藏" : "收藏",
            allFavorited ? "\uE735" : "\uE734",
            () => _ = BatchToggleFavoriteAsync()));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateContextMenuItem(
            "移回原目录",
            "\uE7A7",
            () => _ = BatchRestoreToSourceAsync()));
        flyout.Items.Add(CreateContextMenuItem(
            "删除截图",
            "\uE74D",
            () => _ = BatchDeleteAsync()));
    }

    private void PopulateScreenshotContextFlyout(
        MenuFlyout flyout,
        IReadOnlyList<ScreenshotRecord> contextRecords,
        int index,
        ScreenshotRecord record)
    {
        flyout.Items.Add(CreateContextMenuItem(
            "查看大图",
            "\uE740",
            () =>
            {
                if (!_isBatchBusy)
                {
                    _ = OpenLightboxAsync(contextRecords, index);
                }
            }));
        flyout.Items.Add(CreateContextMenuItem(
            "复制图片",
            "\uE8C8",
            () => _ = CopyRecordImageAsync(record)));
        flyout.Items.Add(CreateContextMenuItem(
            record.IsFavorite ? "取消收藏" : "收藏",
            record.IsFavorite ? "\uE735" : "\uE734",
            () => _ = ToggleRecordFavoriteAsync(record)));
        flyout.Items.Add(CreateContextMenuItem(
            "修改归属…",
            "\uE8EC",
            () => _ = ReassignRecordAsync(record)));
        flyout.Items.Add(CreateContextMenuItem(
            "编辑备注…",
            "\uE70F",
            () => _ = EditRecordNoteAsync(record)));
        flyout.Items.Add(CreateContextMenuItem(
            "在文件管理器中显示",
            "\uE838",
            () => RevealRecordInFileManager(record)));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateContextMenuItem(
            "移回原目录",
            "\uE7A7",
            () => _ = RestoreRecordToSourceAsync(record)));
        flyout.Items.Add(CreateContextMenuItem(
            "删除截图",
            "\uE74D",
            () => _ = DeleteRecordAsync(record)));
    }

    private MenuFlyout BuildGameCardContextFlyout(
        string gameKey,
        IReadOnlyList<ScreenshotRecord> records,
        HostGameInfo? liveGame)
    {
        var flyout = new MenuFlyout();
        flyout.Items.Add(CreateContextMenuItem(
            "查看该作截图",
            "\uE91B",
            () => OpenGameGroup(gameKey)));

        MenuFlyoutItem detailItem = CreateContextMenuItem(
            "打开游戏详情",
            "\uE8A7",
            () =>
            {
                if (liveGame is not null)
                {
                    OpenGameDetail(liveGame.Uuid);
                }
            });
        detailItem.IsEnabled = liveGame is not null;
        flyout.Items.Add(detailItem);
        flyout.Items.Add(CreateContextMenuItem(
            "在文件管理器中打开",
            "\uE838",
            () => OpenContainingFolder(records[0])));
        return flyout;
    }

    private static MenuFlyoutItem CreateContextMenuItem(string label, string glyph, Action onClick)
    {
        var item = new MenuFlyoutItem
        {
            Text = label,
            Icon = new FontIcon { Glyph = glyph }
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    private async Task CopyRecordImageAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy)
        {
            return;
        }

        string? fullPath = TryGetFullPath(record);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            ShowPageStatus("图片文件不存在，无法复制", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, "图片文件不存在，无法复制。");
            return;
        }

        try
        {
            await LightboxOverlay.CopyImageFileToClipboardAsync(fullPath);
            ShowPageStatus("已复制图片到剪贴板");
            Plugin.SafeLog(InfoBarSeverity.Success, "已复制图片到剪贴板");
        }
        catch (Exception ex)
        {
            ShowPageStatus($"复制图片失败：{ex.Message}", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, $"复制图片到剪贴板失败: {ex.Message}");
        }
    }

    private async Task ToggleRecordFavoriteAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy || Plugin.Archive is not { } archive)
        {
            return;
        }

        bool next = !record.IsFavorite;
        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            !next && string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal)
                ? new HashSet<string>(StringComparer.Ordinal) { record.Id }
                : null);
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        try
        {
            (bool ok, string? error) = await archive.SetFavoriteAsync(record.Id, next);
            if (!ok)
            {
                Plugin.SafeLog(InfoBarSeverity.Warning, $"收藏操作失败: {error ?? "操作失败"}");
                return;
            }

            record.IsFavorite = next;
            Plugin.SafeLog(
                InfoBarSeverity.Success,
                next ? "已收藏截图" : "已取消收藏截图");
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"收藏操作失败: {ex.Message}");
        }
        finally
        {
            _isBatchBusy = false;
            ReloadAfterGalleryAction(scrollAnchor);
        }
    }

    private async Task ReassignRecordAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy || Plugin.Archive is not { } archive)
        {
            return;
        }

        List<HostGameInfo> games = Plugin.HostApi is { } hostApi
            ? Plugin.Catalog.Extract(hostApi)
            : _games.ToList();
        Guid? currentUuid = Guid.TryParse(record.GameUuid, out Guid parsed) && parsed != Guid.Empty
            ? parsed
            : null;
        GamePickResult? picked = await GamePickerDialog.ShowAsync(
            "修改归属",
            games,
            currentUuid,
            allowUnclassified: true,
            ShowDialogGuardedAsync,
            allowAllGames: false);
        if (picked is null || !_isPageLoaded || _disposed || _isBatchBusy)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(StringComparer.Ordinal) { record.Id });
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        try
        {
            (bool ok, string? error) = await archive.ReassignRecordAsync(
                record.Id,
                picked.SelectedGame,
                _settings);
            if (!ok)
            {
                Plugin.SafeLog(InfoBarSeverity.Warning, $"修改归属失败: {error ?? "操作失败"}");
                return;
            }

            string? oldPath = TryGetFullPath(record);
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            ScreenshotRecord? updated = Plugin.Store.LoadIndex()
                .FirstOrDefault(candidate => string.Equals(candidate.Id, record.Id, StringComparison.Ordinal));
            if (updated is not null)
            {
                string? newPath = TryGetFullPath(updated);
                if (!string.IsNullOrWhiteSpace(newPath))
                {
                    ThumbnailLoader.InvalidatePath(newPath);
                }
            }

            Plugin.SafeLog(InfoBarSeverity.Success, $"已归属到：{picked.DisplayName}");
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"修改归属失败: {ex.Message}");
        }
        finally
        {
            _isBatchBusy = false;
            ReloadAfterGalleryAction(scrollAnchor);
        }
    }

    private async Task EditRecordNoteAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy || Plugin.Archive is not { } archive)
        {
            return;
        }

        var noteBox = new TextBox
        {
            Text = record.Note ?? string.Empty,
            PlaceholderText = "写点备注…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 128,
            Width = 380
        };
        var dialog = new ContentDialog
        {
            Title = "编辑备注",
            Content = noteBox,
            PrimaryButtonText = "保存",
            SecondaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        ContentDialogResult result = await ShowDialogGuardedAsync(dialog);
        if (result == ContentDialogResult.None ||
            !_isPageLoaded ||
            _disposed ||
            _isBatchBusy)
        {
            return;
        }

        string text = noteBox.Text ?? string.Empty;
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        try
        {
            if (result == ContentDialogResult.Secondary)
            {
                (bool ok, string? error) = await archive.SetNoteAsync(record.Id, null);
                if (!ok)
                {
                    Plugin.SafeLog(InfoBarSeverity.Warning, $"保存备注失败: {error ?? "操作失败"}");
                    return;
                }

                record.Note = null;
                Plugin.SafeLog(InfoBarSeverity.Success, "备注已清空");
            }
            else
            {
                (bool ok, string? error) = await archive.SetNoteAsync(record.Id, text);
                if (!ok)
                {
                    Plugin.SafeLog(InfoBarSeverity.Warning, $"保存备注失败: {error ?? "操作失败"}");
                    return;
                }

                record.Note = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                Plugin.SafeLog(InfoBarSeverity.Success, "备注已更新");
            }
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"保存备注失败: {ex.Message}");
        }
        finally
        {
            _isBatchBusy = false;
            ReloadAfterGalleryAction();
        }
    }

    private void RevealRecordInFileManager(ScreenshotRecord record)
    {
        string? fullPath = TryGetFullPath(record);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, "图片文件不存在，无法在文件管理器中显示。");
            string? directory = string.IsNullOrWhiteSpace(fullPath) ? null : Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                string dirToOpen = directory;
                ShowPageStatus(
                    "图片文件不存在（可能已被外部删除或移动）",
                    isError: true,
                    actionLabel: "打开所在目录",
                    onAction: () => OpenDirectoryInExplorer(dirToOpen));
            }
            else
            {
                ShowPageStatus("图片文件及所在目录均不存在", isError: true);
            }

            return;
        }

        try
        {
            Process.Start("explorer.exe", $"/select,\"{fullPath}\"");
        }
        catch (Exception ex)
        {
            ShowPageStatus($"在文件管理器中显示失败：{ex.Message}", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, $"在文件管理器中显示失败: {ex.Message}");
        }
    }

    private void OpenDirectoryInExplorer(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            ShowPageStatus("目录不存在，无法打开", isError: true);
            return;
        }

        try
        {
            Process.Start("explorer.exe", $"\"{directory}\"");
        }
        catch (Exception ex)
        {
            ShowPageStatus($"打开目录失败：{ex.Message}", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, $"打开截图目录失败: {ex.Message}");
        }
    }

    private async Task RestoreRecordToSourceAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy || Plugin.Archive is not { } archive)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(StringComparer.Ordinal) { record.Id });
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        try
        {
            string? oldPath = TryGetFullPath(record);
            (bool restored, _, string? error) =
                await archive.RestoreRecordToSourceAsync(record.Id, _settings, addToIgnoredHistory: true);
            if (!restored)
            {
                ShowPageStatus($"移回原目录失败：{error ?? "未知错误"}", isError: true);
                Plugin.SafeLog(InfoBarSeverity.Warning, $"移回原目录失败：{error ?? "未知错误"}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            ShowPageStatus("已移回原目录");
        }
        catch (Exception ex)
        {
            ShowPageStatus($"移回原目录失败：{ex.Message}", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, $"移回原目录失败: {ex.Message}");
        }
        finally
        {
            _isBatchBusy = false;
            ReloadAfterGalleryAction(scrollAnchor);
        }
    }

    private async Task DeleteRecordAsync(ScreenshotRecord record)
    {
        if (_isBatchBusy || Plugin.Archive is not { } archive)
        {
            return;
        }

        var deleteFileCheck = new CheckBox
        {
            Content = "同时删除磁盘上的图片文件",
            IsChecked = true
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = $"确定删除“{record.OriginalFileName}”吗？此操作无法撤销。",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(deleteFileCheck);
        var dialog = new ContentDialog
        {
            Title = "删除截图",
            Content = content,
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        ContentDialogResult result = await ShowDialogGuardedAsync(dialog);
        if (result != ContentDialogResult.Primary ||
            !_isPageLoaded ||
            _disposed ||
            _isBatchBusy)
        {
            return;
        }

        GridScrollAnchor? scrollAnchor = CaptureGridScrollAnchor(
            new HashSet<string>(StringComparer.Ordinal) { record.Id });
        bool deletePhysicalFile = deleteFileCheck.IsChecked == true;
        _isBatchBusy = true;
        RefreshSelectionToolbar();
        try
        {
            string? oldPath = TryGetFullPath(record);
            (bool ok, string? error) = await archive.DeleteRecordAsync(
                record.Id,
                deletePhysicalFile,
                _settings);
            if (!ok)
            {
                Plugin.SafeLog(InfoBarSeverity.Warning, $"删除截图失败: {error ?? "操作失败"}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            Plugin.SafeLog(
                InfoBarSeverity.Success,
                deletePhysicalFile ? "已删除截图及文件" : "已从相册移除截图");
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"删除截图失败: {ex.Message}");
        }
        finally
        {
            _isBatchBusy = false;
            ReloadAfterGalleryAction(scrollAnchor);
        }
    }

    private void ReloadAfterGalleryAction(GridScrollAnchor? scrollAnchor = null)
    {
        CancelRefresh();
        _refreshPending = false;
        if (_isPageLoaded && !_disposed)
        {
            double preservedOffset = _scrollViewer.VerticalOffset;
            ReloadData();
            RenderActiveView(resetScroll: false, scrollOffsetOverride: preservedOffset, scrollAnchor: scrollAnchor);
        }
        else
        {
            RefreshSelectionToolbar();
        }
    }

    private Border BuildEmptyAlbumState() => BuildEmptyState(
        "\uE91B",
        "还没有已归档的截图",
        "开启自动归档后，Magpie（以及可选开启的 Windows 原生）新截图会按当前游玩作品自动整理；也可以立即扫描现有截图并按游玩记录智能归类。",
        new EmptyAction("扫描并整理截图", "\uE81C", true, OpenHistoryOrganizer));

    private Border BuildSearchEmptyState() => BuildEmptyState(
        "\uE721",
        "没有找到匹配的截图",
        $"没有与“{_searchText.Trim()}”匹配的游戏名、文件名或备注。",
        new EmptyAction("清除搜索", null, true, () => _searchBox.Text = string.Empty));

    private Border BuildFilteredEmptyState()
    {
        if (_onlyMissingFilter)
        {
            return BuildEmptyState(
                "\uE73E",
                "当前没有失联的截图记录",
                "所有已归档截图文件都存在于磁盘上。",
                new EmptyAction("查看全部截图", null, true, ResetFiltersAndShowAll));
        }

        if (string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal))
        {
            string title = _selectedGameKey is not null ? "这个游戏还没有收藏的截图" : "还没有收藏的截图";
            return BuildEmptyState(
                "\uE734",
                title,
                "切换筛选条件，或在灯箱中点击“收藏”，喜欢的画面就会出现在这里。",
                new EmptyAction("清除筛选", null, true, ResetFiltersAndShowAll));
        }

        if (string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal))
        {
            return BuildEmptyState(
                "\uE73E",
                "待归类是空的",
                "所有截图都已经归属到具体游戏。新产生的未知截图会自动出现在这里。",
                new EmptyAction("查看全部截图", null, true, ResetFiltersAndShowAll));
        }

        if (_selectedGameKey is not null)
        {
            string gameName = ResolveSelectedGameDisplayName();
            return BuildEmptyState(
                "\uE7FC",
                "这个游戏还没有截图",
                $"“{gameName}”在当前筛选条件下没有匹配的截图。",
                new EmptyAction("查看全部游戏", null, true, ResetFiltersAndShowAll));
        }

        return BuildSearchEmptyState();
    }

    private Border BuildEmptyState(string glyph, string title, string description, params EmptyAction[] actions)
    {
        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 36, 16, 38)
        };
        stack.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = 30,
            Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Accent),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        TextBlock titleBlock = AlbumTheme.Text(title, 19, AlbumTheme.Primary, FontWeights.SemiBold);
        titleBlock.HorizontalAlignment = HorizontalAlignment.Center;
        titleBlock.TextAlignment = TextAlignment.Center;
        stack.Children.Add(titleBlock);
        TextBlock descriptionBlock = AlbumTheme.Text(description, 13, AlbumTheme.Secondary);
        descriptionBlock.HorizontalAlignment = HorizontalAlignment.Center;
        descriptionBlock.TextAlignment = TextAlignment.Center;
        descriptionBlock.MaxWidth = 560;
        stack.Children.Add(descriptionBlock);

        if (actions.Length > 0)
        {
            var actionRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            foreach (EmptyAction action in actions)
            {
                Button button = AlbumTheme.ActionButton(action.Label, action.Glyph, action.Accent);
                button.Click += (_, _) => action.OnClick();
                actionRow.Children.Add(button);
            }

            stack.Children.Add(actionRow);
        }

        return AlbumTheme.Card(
            stack,
            inner: false,
            radius: AlbumTheme.CardCornerRadius,
            padding: new Thickness(20, 14, 20, 24));
    }

    private async Task OpenLightboxAsync(IReadOnlyList<ScreenshotRecord> records, int index)
    {
        if (_lightbox?.IsOpen == true || records.Count == 0)
        {
            return;
        }

        SaveViewScrollOffset(_activeView, _scrollViewer.VerticalOffset);
        _preLightboxAnchors = CaptureVisibleGridAnchors();
        HidePageStatus();
        _header.Visibility = Visibility.Collapsed;
        _scrollViewer.Visibility = Visibility.Collapsed;
        await EnsureLightbox().OpenAsync(records, index, _settings, _games);
    }

    private void OpenGameDetail(Guid gameUuid)
    {
        IPotatoVnApi? hostApi = Plugin.HostApi;
        if (hostApi is null)
        {
            return;
        }

        try
        {
            Galgame? game = hostApi.GetAllGames()?.FirstOrDefault(candidate => candidate is not null && candidate.Uuid == gameUuid);
            if (game is null)
            {
                Plugin.SafeLog(InfoBarSeverity.Warning, "未在 PotatoVN 游戏库中找到对应作品。");
                return;
            }

            hostApi.NavigateTo(PageEnum.GalgamePage, new GalgamePageNavParameter
            {
                Galgame = game,
                StartGame = false
            });
        }
        catch (Exception ex)
        {
            Plugin.SafeLog(InfoBarSeverity.Warning, $"跳转游戏详情页失败: {ex.Message}");
        }
    }

    private void OpenSelectedGameFolder()
    {
        ScreenshotRecord? record = FindSelectedGameRecord();
        if (record is null)
        {
            ShowPageStatus("该游戏还没有已归档的截图文件夹", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, "该游戏还没有已归档的截图文件夹。");
            return;
        }

        OpenContainingFolder(record);
    }

    private void OpenContainingFolder(ScreenshotRecord record)
    {
        string? fullPath = TryGetFullPath(record);
        string? directory = string.IsNullOrWhiteSpace(fullPath) ? null : Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            ShowPageStatus("截图目录不存在，无法打开", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, "截图目录不存在，无法打开。");
            return;
        }

        OpenDirectoryInExplorer(directory);
    }

    private void ResetFiltersAndShowAll()
    {
        ExitMissingFilter(rerender: false);
        SetSelectedGameKey(null);
        SetMediaFilterSilently("all");
        bool searchChanged = !string.IsNullOrEmpty(_searchText);
        _suppressSearchChange = true;
        try
        {
            _searchBox.Text = string.Empty;
        }
        finally
        {
            _suppressSearchChange = false;
        }

        _searchText = string.Empty;
        if (searchChanged)
        {
            MarkAllViewsDirty();
        }

        _selectedRecordIds.Clear();
        RefreshFilterLabels();
        if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            RenderActiveView(resetScroll: true);
        }
        else
        {
            SwitchToView("grid");
        }
    }

    private void ShowUnclassifiedGrid()
    {
        SetSelectedGameKey(null);
        SetMediaFilterSilently("unclassified");
        _selectedRecordIds.Clear();
        RefreshFilterLabels();
        if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            RenderActiveView(resetScroll: true);
        }
        else
        {
            SwitchToView("grid");
        }
    }

    private void SetMediaFilterSilently(string filter)
    {
        string normalizedFilter = NormalizeMediaFilter(filter);
        if (!string.Equals(_mediaFilter, normalizedFilter, StringComparison.Ordinal))
        {
            _mediaFilter = normalizedFilter;
            MarkAllViewsDirty();
        }

        _updatingToolbar = true;
        try
        {
            UpdateMediaFilterVisuals();
        }
        finally
        {
            _updatingToolbar = false;
        }
    }

    private void UpdateMediaFilterVisuals()
    {
        _mediaAllItem.IsChecked = string.Equals(_mediaFilter, "all", StringComparison.Ordinal);
        _mediaFavoritesItem.IsChecked = string.Equals(_mediaFilter, "favorites", StringComparison.Ordinal);
        _mediaUnclassifiedItem.IsChecked = string.Equals(_mediaFilter, "unclassified", StringComparison.Ordinal);
        _mediaUnclassifiedItem.IsEnabled = !HasSpecificGameFilter();
        _mediaFilterText.Text = _mediaFilter switch
        {
            "favorites" => _mediaFavoritesItem.Text,
            "unclassified" => _mediaUnclassifiedItem.Text,
            _ => _mediaAllItem.Text
        };
    }

    private bool HasSpecificGameFilter() =>
        _selectedGameKey is not null &&
        !string.Equals(_selectedGameKey, "unclassified", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeMediaFilter(string? rawFilter) => rawFilter switch
    {
        "favorites" => "favorites",
        "unclassified" => "unclassified",
        _ => "all"
    };

    private bool TryGetSelectedGameUuid(out Guid uuid)
    {
        const string prefix = "uuid:";
        if (_selectedGameKey is not null &&
            _selectedGameKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(_selectedGameKey[prefix.Length..], out uuid) &&
            uuid != Guid.Empty)
        {
            return true;
        }

        uuid = Guid.Empty;
        return false;
    }

    private HostGameInfo? ResolveSelectedHostGame()
    {
        return TryGetSelectedGameUuid(out Guid uuid) &&
               _gamesByUuid.TryGetValue(uuid, out HostGameInfo? game)
            ? game
            : null;
    }

    private ScreenshotRecord? FindSelectedGameRecord()
    {
        if (_selectedGameKey is null)
        {
            return null;
        }

        return _records.FirstOrDefault(record =>
            !IsUnclassified(record) &&
            string.Equals(GetGameGroupKey(record), _selectedGameKey, StringComparison.Ordinal));
    }

    private string ResolveSelectedGameDisplayName()
    {
        if (_selectedGameKey is null)
        {
            return "全部游戏";
        }

        if (ResolveSelectedHostGame() is { } game && !string.IsNullOrWhiteSpace(game.DisplayName))
        {
            return game.DisplayName;
        }

        ScreenshotRecord? record = FindSelectedGameRecord();
        if (record is not null)
        {
            return ResolveGameName(record);
        }

        return "全部游戏";
    }

    private string? ResolveGameCoverPath(ScreenshotRecord latest, HostGameInfo? game)
    {
        if (game is not null)
        {
            foreach (string? candidate in new[] { game.CoverImagePath, game.HeaderImagePath })
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        string? latestPath = TryGetFullPath(latest);
        if (!string.IsNullOrWhiteSpace(latestPath) && File.Exists(latestPath))
        {
            return latestPath;
        }

        return null;
    }

    private HostGameInfo? ResolveGameInfo(ScreenshotRecord record)
    {
        return Guid.TryParse(record.GameUuid, out Guid uuid) &&
               uuid != Guid.Empty &&
               _gamesByUuid.TryGetValue(uuid, out HostGameInfo? game)
            ? game
            : null;
    }

    private string ResolveGameName(ScreenshotRecord record)
    {
        if (Guid.TryParse(record.GameUuid, out Guid uuid) &&
            uuid != Guid.Empty &&
            _gamesByUuid.TryGetValue(uuid, out HostGameInfo? game) &&
            !string.IsNullOrWhiteSpace(game.DisplayName))
        {
            return game.DisplayName;
        }

        if (!string.IsNullOrWhiteSpace(record.GameNameSnapshot))
        {
            return record.GameNameSnapshot;
        }

        return "未归类";
    }

    private static bool IsUnclassified(ScreenshotRecord record) => string.IsNullOrWhiteSpace(record.GameUuid);

    private static string GetGameGroupKey(ScreenshotRecord record)
    {
        if (Guid.TryParse(record.GameUuid, out Guid uuid) && uuid != Guid.Empty)
        {
            return "uuid:" + uuid.ToString("D");
        }

        return "name:" + (record.GameNameSnapshot ?? string.Empty);
    }

    private bool MatchesSearch(ScreenshotRecord record)
    {
        string query = _searchText.Trim();
        if (query.Length == 0)
        {
            return true;
        }

        string fileName = Path.GetFileName(record.RelativePath ?? string.Empty);
        return Contains(ResolveGameName(record)) ||
               Contains(record.GameNameSnapshot) ||
               Contains(record.OriginalFileName) ||
               Contains(fileName) ||
               Contains(record.Note);

        bool Contains(string? value) => !string.IsNullOrWhiteSpace(value) &&
                                        value.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private string? TryGetFullPath(ScreenshotRecord record)
    {
        return ScreenshotArchiveService.ResolveArchiveFilePath(_settings.ArchiveRoot, record.RelativePath);
    }

    private void PruneSelectionToVisibleGrid()
    {
        if (!_multiSelectMode || _visibleGridRecords.Count == 0)
        {
            _selectedRecordIds.Clear();
            return;
        }

        var visibleIds = new HashSet<string>(
            _visibleGridRecords.Select(static record => record.Id),
            StringComparer.Ordinal);
        _selectedRecordIds.RemoveWhere(id => !visibleIds.Contains(id));
    }

    private static RadialGradientBrush CreateFavoriteStarHaloBrush()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Windows.Foundation.Point(0.5, 0.53),
            GradientOrigin = new Windows.Foundation.Point(0.5, 0.53),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(115, 0, 0, 0), Offset = 0.00 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(95, 0, 0, 0), Offset = 0.30 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(46, 0, 0, 0), Offset = 0.52 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(12, 0, 0, 0), Offset = 0.76 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 0, 0, 0), Offset = 1.00 });
        return brush;
    }

    private static Grid CreateFavoriteStarBadge()
    {
        var starPoints = new PointCollection();
        foreach (Windows.Foundation.Point pt in FavoriteStarPoints)
        {
            starPoints.Add(pt);
        }

        var badge = new Grid
        {
            Width = 28,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 3, 3),
            IsHitTestVisible = false
        };

        badge.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 28,
            Height = 28,
            Fill = FavoriteStarHaloBrush,
            IsHitTestVisible = false
        });

        badge.Children.Add(new Microsoft.UI.Xaml.Shapes.Polygon
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Points = starPoints,
            Fill = GoldBrush,
            IsHitTestVisible = false
        });

        return badge;
    }

    private static void EnsureTileSelectionVisuals(TileRef tile, GridTilePalette palette)
    {
        if (tile.SelectionRing is not null)
        {
            return;
        }

        var selectionRing = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.CardCornerRadius),
            BorderThickness = new Thickness(2),
            BorderBrush = palette.AccentFill,
            Background = null,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        var selectionCheck = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 12,
            Foreground = palette.TextOnAccent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var selectionIndicator = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 8, 0, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = selectionCheck
        };
        tile.Overlay.Children.Add(selectionRing);
        tile.Overlay.Children.Add(selectionIndicator);
        tile.SelectionRing = selectionRing;
        tile.Indicator = selectionIndicator;
        tile.Check = selectionCheck;
    }

    private void UpdateTileSelectionVisuals()
    {
        if (!_multiSelectMode)
        {
            foreach (TileRef tile in _tileRefs)
            {
                if (tile.SelectionRing is not null)
                {
                    tile.SelectionRing.Visibility = Visibility.Collapsed;
                }

                if (tile.Indicator is not null)
                {
                    tile.Indicator.Visibility = Visibility.Collapsed;
                }

                if (tile.Check is not null)
                {
                    tile.Check.Visibility = Visibility.Collapsed;
                }
            }

            return;
        }

        GridTilePalette palette = CreateGridTilePalette();
        foreach (TileRef tile in _tileRefs)
        {
            EnsureTileSelectionVisuals(tile, palette);
            bool selected = _selectedRecordIds.Contains(tile.RecordId);
            tile.Indicator!.Visibility = Visibility.Visible;
            ApplyTileSelectionVisual(tile.SelectionRing!, tile.Indicator!, tile.Check!, selected, palette);
        }
    }

    private static void ApplyTileSelectionVisual(
        Border selectionRing,
        Border indicator,
        FontIcon check,
        bool selected,
        GridTilePalette palette)
    {
        if (selected)
        {
            selectionRing.BorderBrush = palette.AccentFill;
            selectionRing.Visibility = Visibility.Visible;
            indicator.Background = palette.AccentFill;
            indicator.BorderBrush = null;
            indicator.BorderThickness = new Thickness(0);
            check.Foreground = palette.TextOnAccent;
            check.Visibility = Visibility.Visible;
            return;
        }

        selectionRing.Visibility = Visibility.Collapsed;
        indicator.Background = SelectionUncheckedBrush;
        indicator.BorderBrush = palette.ControlStrongStroke;
        indicator.BorderThickness = new Thickness(1);
        check.Visibility = Visibility.Collapsed;
    }

    private static Button CreateViewModeButton(string glyph, string tooltip)
    {
        var button = new Button
        {
            Content = new FontIcon
            {
                Glyph = glyph,
                FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            Width = 32,
            Height = 32,
            MinWidth = 32,
            MinHeight = 32,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(button, tooltip);
        return button;
    }

    private void ResetGridViewLoads()
    {
        CancelViewLoads(ref _gridViewCts);
        _gridViewCts = new CancellationTokenSource();
        _gridLazyLoader.Reset(_gridViewCts.Token);
    }

    private void ResetGamesViewLoads()
    {
        CancelViewLoads(ref _gamesViewCts);
        _gamesViewCts = new CancellationTokenSource();
        _gamesLazyLoader.Reset(_gamesViewCts.Token);
    }

    private void CancelViewLoads()
    {
        CancelViewLoads(ref _gridViewCts);
        CancelViewLoads(ref _gamesViewCts);
    }

    private static void CancelViewLoads(ref CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch
        {
        }
        finally
        {
            cts = null;
        }
    }

    private void CancelRefresh()
    {
        if (_refreshCts is null)
        {
            return;
        }

        try
        {
            _refreshCts.Cancel();
            _refreshCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _refreshCts = null;
        }
    }

    private void CancelSearch()
    {
        if (_searchCts is null)
        {
            return;
        }

        try
        {
            _searchCts.Cancel();
            _searchCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _searchCts = null;
        }
    }

    private void ScheduleMissingFilesCheck(bool force = false)
    {
        CancelMissingFilesCheck();
        if (!_isPageLoaded || _disposed || _records.Count == 0)
        {
            HideMissingFilesBanner();
            return;
        }

        string archiveRoot = _settings.ArchiveRoot;
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            HideMissingFilesBanner();
            return;
        }

        if (!force &&
            _lastMissingCheckIndexTicks == _cachedIndexWriteTicks &&
            _lastMissingIdsSnapshot is not null &&
            (DateTime.UtcNow.Ticks - _lastMissingCheckUtcTicks) < TimeSpan.FromSeconds(30).Ticks)
        {
            if (!_lastMissingArchiveRootMissing && _lastMissingIdsSnapshot.Count == 0)
            {
                _missingRecordIds.Clear();
                HideMissingFilesBanner();
                return;
            }
        }

        var cts = new CancellationTokenSource();
        _missingCheckCts = cts;
        _ = CheckMissingFilesAsync(archiveRoot, cts);
    }

    private async Task CheckMissingFilesAsync(string archiveRoot, CancellationTokenSource cts)
    {
        bool archiveRootExists;
        List<string> missingIds;
        try
        {
            (archiveRootExists, missingIds) = await Task.Run(() =>
            {
                if (cts.IsCancellationRequested)
                {
                    return (true, new List<string>());
                }

                if (!Directory.Exists(archiveRoot))
                {
                    return (false, new List<string>());
                }

                return (true, Plugin.Store.FindMissingRecordIds(archiveRoot, cts.Token));
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (!ReferenceEquals(_missingCheckCts, cts) || cts.IsCancellationRequested || !_isPageLoaded || _disposed)
        {
            return;
        }

        _lastMissingCheckUtcTicks = DateTime.UtcNow.Ticks;
        _lastMissingCheckIndexTicks = _cachedIndexWriteTicks;
        _lastMissingArchiveRootMissing = !archiveRootExists;
        _lastMissingIdsSnapshot = missingIds;

        if (!archiveRootExists)
        {
            _missingRecordIds.Clear();
            if (_onlyMissingFilter)
            {
                ExitMissingFilter(rerender: true);
            }

            if (_dismissedArchiveRootMissing)
            {
                return;
            }

            _missingBannerTitle.Text = "归档目录暂不可访问";
            _missingBannerMessage.Text = "当前找不到截图归档目录（若存放在移动硬盘，请先确认已连接）。";
            _locateMissingButton.Visibility = Visibility.Collapsed;
            _pruneMissingButton.Visibility = Visibility.Collapsed;
            _missingFilesBanner.Tag = "archive_root_missing";
            ApplyMissingBannerTheme();
            _missingFilesBanner.Visibility = Visibility.Visible;
            return;
        }

        _dismissedArchiveRootMissing = false;
        _missingRecordIds.Clear();
        foreach (string id in missingIds)
        {
            _missingRecordIds.Add(id);
        }

        int missingCount = _missingRecordIds.Count;
        if (missingCount <= 0)
        {
            _dismissedMissingCount = -1;
            bool wasFilteringMissing = ExitMissingFilter(rerender: false);
            HideMissingFilesBanner();
            if (wasFilteringMissing)
            {
                RenderActiveView(resetScroll: true);
            }

            return;
        }

        if (_dismissedMissingCount == missingCount && !_onlyMissingFilter)
        {
            return;
        }

        _missingBannerTitle.Text = $"发现 {missingCount} 条失联截图记录";
        _missingBannerMessage.Text = _onlyMissingFilter
            ? "当前仅显示失联记录，可右键查看或直接清理。"
            : "对应图片文件已不在磁盘上，可能已被外部删除或移动。";
        _locateMissingButton.Content = _onlyMissingFilter ? "显示全部" : "查看失联项";
        _locateMissingButton.Visibility = Visibility.Visible;
        _pruneMissingButton.Content = $"清理 {missingCount} 条失联记录";
        _pruneMissingButton.Visibility = Visibility.Visible;
        _missingFilesBanner.Tag = missingCount;
        ApplyMissingBannerTheme();
        _missingFilesBanner.Visibility = Visibility.Visible;

        if (_onlyMissingFilter)
        {
            MarkAllViewsDirty();
            RenderActiveView(resetScroll: false);
        }
    }

    private void ToggleMissingFilter()
    {
        if (_isBatchBusy || !_isPageLoaded || _disposed)
        {
            return;
        }

        if (_multiSelectMode)
        {
            ExitSelectionMode(refreshToolbar: false);
        }

        if (_onlyMissingFilter)
        {
            ExitMissingFilter(rerender: true);
            return;
        }

        if (_missingRecordIds.Count == 0)
        {
            HideMissingFilesBanner();
            return;
        }

        _onlyMissingFilter = true;
        SetSelectedGameKey(null);
        SetMediaFilterSilently("all");
        if (!string.IsNullOrEmpty(_searchText))
        {
            _suppressSearchChange = true;
            try
            {
                _searchBox.Text = string.Empty;
            }
            finally
            {
                _suppressSearchChange = false;
            }

            _searchText = string.Empty;
        }

        _selectedRecordIds.Clear();
        _locateMissingButton.Content = "显示全部";
        _missingBannerMessage.Text = "当前仅显示失联记录，可右键查看或直接清理。";
        MarkAllViewsDirty();
        RefreshFilterLabels();
        if (string.Equals(_activeView, "grid", StringComparison.Ordinal))
        {
            RenderActiveView(resetScroll: true);
        }
        else
        {
            SwitchToView("grid");
        }
    }

    private bool ExitMissingFilter(bool rerender)
    {
        if (!_onlyMissingFilter)
        {
            return false;
        }

        _onlyMissingFilter = false;
        _locateMissingButton.Content = "查看失联项";
        _missingBannerMessage.Text = "对应图片文件已不在磁盘上，可能已被外部删除或移动。";
        MarkAllViewsDirty();
        if (rerender && _isPageLoaded && !_disposed)
        {
            RenderActiveView(resetScroll: true);
        }

        return true;
    }

    private void HideMissingFilesBanner()
    {
        _missingFilesBanner.Visibility = Visibility.Collapsed;
        _missingFilesBanner.Tag = null;
    }

    private void ApplyMissingBannerTheme()
    {
        bool lightTheme = AlbumTheme.CurrentTheme == ElementTheme.Light;
        _missingFilesBanner.Background = new SolidColorBrush(lightTheme
            ? Color.FromArgb(255, 255, 244, 206)
            : Color.FromArgb(255, 67, 53, 25));
        _missingFilesBanner.BorderBrush = new SolidColorBrush(lightTheme
            ? Color.FromArgb(80, 157, 93, 0)
            : Color.FromArgb(90, 252, 225, 0));
        _missingBannerIcon.Foreground = new SolidColorBrush(lightTheme
            ? Color.FromArgb(255, 157, 93, 0)
            : Color.FromArgb(255, 252, 225, 0));
        _missingBannerTitle.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        _missingBannerMessage.Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);

        StyleBannerActionButton(_locateMissingButton, lightTheme);
        StyleBannerActionButton(_pruneMissingButton, lightTheme);
        AlbumTheme.StyleSubtleButton(_dismissMissingBannerButton);
    }

    private static void StyleBannerActionButton(Button button, bool lightTheme)
    {
        AlbumTheme.StyleSubtleButton(button, AlbumTheme.ControlCornerRadius);
        Brush bg = new SolidColorBrush(lightTheme
            ? Color.FromArgb(170, 255, 255, 255)
            : Color.FromArgb(34, 255, 255, 255));
        Brush hoverBg = new SolidColorBrush(lightTheme
            ? Color.FromArgb(225, 255, 255, 255)
            : Color.FromArgb(52, 255, 255, 255));
        Brush border = new SolidColorBrush(lightTheme
            ? Color.FromArgb(56, 120, 74, 0)
            : Color.FromArgb(68, 255, 255, 255));
        Brush fg = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        button.Background = bg;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        button.Foreground = fg;
        AlbumTheme.SetResourceBrush(button, "ButtonBackground", bg);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPointerOver", hoverBg);
        AlbumTheme.SetResourceBrush(button, "ButtonBackgroundPressed", hoverBg);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrush", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPointerOver", border);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPressed", border);
        AlbumTheme.SetResourceBrush(button, "ButtonForeground", fg);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPointerOver", fg);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPressed", fg);
    }

    private void CancelMissingFilesCheck()
    {
        CancellationTokenSource? cts = _missingCheckCts;
        if (cts is null)
        {
            return;
        }

        _missingCheckCts = null;
        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch
        {
        }
    }

    private async Task PruneMissingRecordsAsync()
    {
        if (_isBatchBusy || !_isPageLoaded || _disposed)
        {
            return;
        }

        string archiveRoot = _settings.ArchiveRoot;
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            ShowPageStatus("归档目录不存在，已取消清理", isError: true);
            return;
        }

        _pruneMissingButton.IsEnabled = false;
        try
        {
            (bool archiveRootExists, int missingCount) = await Task.Run(() =>
                (Directory.Exists(archiveRoot), Plugin.Store.CountMissingFiles(archiveRoot)));
            if (!_isPageLoaded || _disposed)
            {
                return;
            }

            if (!archiveRootExists)
            {
                ShowPageStatus("归档目录不存在，已取消清理", isError: true);
                return;
            }

            if (missingCount <= 0)
            {
                _missingRecordIds.Clear();
                _dismissedMissingCount = -1;
                HideMissingFilesBanner();
                ExitMissingFilter(rerender: true);
                ShowPageStatus("索引完整，无需清理");
                return;
            }

            var dialog = new ContentDialog
            {
                Title = "清理失联记录",
                Content = $"检测到 {missingCount} 条截图记录对应的文件已不存在。\n\n确认从相册索引中移除这些失联记录吗？此操作不会删除任何现存图片文件。",
                PrimaryButtonText = $"清理 {missingCount} 条",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            ContentDialogResult result = await ShowDialogGuardedAsync(dialog);
            if (result != ContentDialogResult.Primary || !_isPageLoaded || _disposed)
            {
                return;
            }

            _isBatchBusy = true;
            RefreshSelectionToolbar();
            int removed = await Task.Run(() => Plugin.Store.PruneMissingFiles(archiveRoot));
            InvalidateCache();
            ThumbnailLoader.Clear();
            _missingRecordIds.Clear();
            ExitMissingFilter(rerender: false);
            _dismissedMissingCount = -1;
            HideMissingFilesBanner();
            if (_multiSelectMode)
            {
                ExitSelectionMode(refreshToolbar: false);
            }

            Plugin.SafeLog(InfoBarSeverity.Success, $"已清理 {removed} 条失联记录");
            ShowPageStatus(removed > 0 ? $"已清理 {removed} 条失联记录" : "索引完整，无需清理");
        }
        catch (Exception ex)
        {
            ShowPageStatus($"清理失联记录失败：{ex.Message}", isError: true);
            Plugin.SafeLog(InfoBarSeverity.Warning, $"清理失联记录失败: {ex.Message}");
        }
        finally
        {
            _pruneMissingButton.IsEnabled = true;
            if (_isBatchBusy)
            {
                _isBatchBusy = false;
                ReloadAfterGalleryAction();
            }
        }
    }

    private void ShowPageStatus(string text, bool isError = false, string? actionLabel = null, Action? onAction = null)
    {
        if (_disposed)
        {
            return;
        }

        _pageStatusText.Text = text;
        _pageStatusIsError = isError;
        bool hasAction = !string.IsNullOrWhiteSpace(actionLabel) && onAction is not null;
        _pageStatusAction = hasAction ? onAction : null;
        _pageStatusActionButton.Content = hasAction ? actionLabel : string.Empty;
        _pageStatusActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        _pageStatusToast.IsHitTestVisible = hasAction;
        ApplyPageStatusTheme();
        _pageStatusToast.Visibility = Visibility.Visible;
        RestartPageStatusTimer(hasAction ? 5500 : 2500);
    }

    private void HidePageStatus()
    {
        CancelPageStatusTimer();
        _pageStatusToast.Visibility = Visibility.Collapsed;
        _pageStatusToast.IsHitTestVisible = false;
        _pageStatusText.Text = string.Empty;
        _pageStatusAction = null;
        _pageStatusActionButton.Visibility = Visibility.Collapsed;
        _pageStatusIsError = false;
    }

    private void RestartPageStatusTimer(int durationMilliseconds)
    {
        CancelPageStatusTimer();
        var cts = new CancellationTokenSource();
        _pageStatusCts = cts;
        _ = AutoHidePageStatusAsync(cts, durationMilliseconds);
    }

    private async Task AutoHidePageStatusAsync(CancellationTokenSource cts, int durationMilliseconds)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(durationMilliseconds), cts.Token);
            if (!ReferenceEquals(_pageStatusCts, cts) || cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            _pageStatusCts = null;
            _pageStatusToast.Visibility = Visibility.Collapsed;
            _pageStatusToast.IsHitTestVisible = false;
            _pageStatusText.Text = string.Empty;
            _pageStatusAction = null;
            _pageStatusActionButton.Visibility = Visibility.Collapsed;
            _pageStatusIsError = false;
            cts.Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch
        {
        }
    }

    private void CancelPageStatusTimer()
    {
        CancellationTokenSource? cts = _pageStatusCts;
        if (cts is null)
        {
            return;
        }

        _pageStatusCts = null;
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

    private void ApplyPageStatusTheme()
    {
        bool lightTheme = AlbumTheme.CurrentTheme == ElementTheme.Light;
        Color toastBackground = lightTheme
            ? Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xEC, 0x20, 0x24, 0x2E);
        Color toastBorder = lightTheme
            ? Color.FromArgb(0x24, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
        _pageStatusToast.Background = new SolidColorBrush(toastBackground);
        _pageStatusToast.BorderBrush = new SolidColorBrush(toastBorder);
        _pageStatusText.Foreground = _pageStatusIsError
            ? new SolidColorBrush(lightTheme
                ? Color.FromArgb(255, 185, 28, 28)
                : Color.FromArgb(255, 255, 154, 154))
            : AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        AlbumTheme.StyleSubtleButton(_pageStatusActionButton, AlbumTheme.ControlCornerRadius);
        Brush actionBg = AlbumTheme.GetBrush(null, AlbumTheme.Subtle);
        Brush actionStroke = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);
        Brush actionFg = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        _pageStatusActionButton.Background = actionBg;
        _pageStatusActionButton.BorderBrush = actionStroke;
        _pageStatusActionButton.BorderThickness = new Thickness(1);
        _pageStatusActionButton.Foreground = actionFg;
        AlbumTheme.SetResourceBrush(_pageStatusActionButton, "ButtonBackground", actionBg);
        AlbumTheme.SetResourceBrush(_pageStatusActionButton, "ButtonBorderBrush", actionStroke);
        AlbumTheme.SetResourceBrush(_pageStatusActionButton, "ButtonBorderBrushPointerOver", actionStroke);
        AlbumTheme.SetResourceBrush(_pageStatusActionButton, "ButtonBorderBrushPressed", actionStroke);
        AlbumTheme.SetResourceBrush(_pageStatusActionButton, "ButtonForeground", actionFg);
    }

    private sealed record EmptyAction(string Label, string? Glyph, bool Accent, Action OnClick);

    private sealed record GameFilterOption(
        string Key,
        string DisplayName,
        int Count,
        DateTimeOffset LatestCapturedAt,
        HostGameInfo? HostGame);

    private sealed record GridScrollAnchor(
        string RecordId,
        double ViewportY,
        double FallbackOffset);

    private sealed record GridTilePalette(
        Brush Surface,
        Brush Stroke,
        Brush HoverStroke,
        Brush Muted,
        Brush AccentFill,
        Brush TextOnAccent,
        Brush ControlStrongStroke,
        Brush HoverBackdrop,
        Brush HoverBorder);

    private sealed class TileRef
    {
        public TileRef(string recordId, FrameworkElement container, Grid overlay)
        {
            RecordId = recordId;
            Container = container;
            Overlay = overlay;
        }

        public string RecordId { get; }
        public FrameworkElement Container { get; }
        public Grid Overlay { get; }
        public Border? SelectionRing { get; set; }
        public Border? Indicator { get; set; }
        public FontIcon? Check { get; set; }
    }
}
