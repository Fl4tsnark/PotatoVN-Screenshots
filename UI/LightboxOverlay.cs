using System.Diagnostics;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace PotatoVN.ScreenshotAlbum.UI;

internal sealed class LightboxOverlay : Grid
{
    private readonly Func<ContentDialog, Task<ContentDialogResult>> _showDialog;
    private readonly Action<bool> _closed;
    private readonly Action<InfoBarSeverity, string> _log;
    private readonly Image _image;
    private readonly Image _coverIconImage;
    private readonly FontIcon _coverIconFallback;
    private readonly Border _coverIconHost;
    private readonly ProgressRing _loadingRing;
    private readonly TextBlock _errorText;
    private readonly TextBlock _gameTitle;
    private readonly TextBlock _metaText;
    private readonly TextBlock _indexText;
    private readonly TextBlock _statusText;
    private readonly Button _statusActionButton;
    private readonly Border _statusToast;
    private Action? _statusAction;
    private readonly Button _previousButton;
    private readonly Button _nextButton;
    private readonly Button _closeButton;
    private readonly Button _favoriteButton;
    private readonly FontIcon _favoriteIcon;
    private readonly Button _copyButton;
    private readonly Button _deleteButton;
    private readonly Button _moreButton;

    private List<ScreenshotRecord> _items = new();
    private IReadOnlyList<HostGameInfo> _games = Array.Empty<HostGameInfo>();
    private AlbumSettings _settings = new();
    private int _index = -1;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _statusCts;
    private long _loadVersion;
    private long _sessionVersion;
    private bool _actionInProgress;
    private bool _hasMutations;
    private bool _statusIsError;

    public LightboxOverlay(
        Func<ContentDialog, Task<ContentDialogResult>> showDialog,
        Action<bool> closed,
        Action<InfoBarSeverity, string> log)
    {
        _showDialog = showDialog;
        _closed = closed;
        _log = log;

        Background = null;
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = true;

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _closeButton = CreateActionButton("返回", "\uE76B", out _, out _);
        ToolTipService.SetToolTip(_closeButton, "返回画廊 (Esc)");
        _closeButton.Click += (_, _) => Close();

        _coverIconFallback = new FontIcon
        {
            Glyph = "\uE7FC",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _coverIconImage = new Image
        {
            Width = 20,
            Height = 20,
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed
        };
        var coverLayers = new Grid { Width = 20, Height = 20 };
        coverLayers.Children.Add(_coverIconFallback);
        coverLayers.Children.Add(_coverIconImage);
        _coverIconHost = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = coverLayers
        };
        _gameTitle = new TextBlock
        {
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var centerTitle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        centerTitle.Children.Add(_coverIconHost);
        centerTitle.Children.Add(_gameTitle);

        _indexText = new TextBlock
        {
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextAlignment = TextAlignment.Right,
            MinWidth = 110
        };

        var leftSlot = new Grid
        {
            MinWidth = 110,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        _closeButton.HorizontalAlignment = HorizontalAlignment.Left;
        leftSlot.Children.Add(_closeButton);

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(leftSlot, 0);
        Grid.SetColumn(centerTitle, 1);
        Grid.SetColumn(_indexText, 2);
        headerGrid.Children.Add(leftSlot);
        headerGrid.Children.Add(centerTitle);
        headerGrid.Children.Add(_indexText);

        var header = new Border
        {
            Background = null,
            Padding = new Thickness(12, 6, 12, 6),
            Child = headerGrid
        };
        Grid.SetRow(header, 0);
        Children.Add(header);

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(52, 6, 52, 6),
            Visibility = Visibility.Collapsed
        };
        _errorText = new TextBlock
        {
            Text = "无法加载图片",
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _loadingRing = new ProgressRing
        {
            IsActive = false,
            Width = 42,
            Height = 42,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _previousButton = CreateIconButton("\uE76B", "上一张 (←)", 40, 16);
        _previousButton.HorizontalAlignment = HorizontalAlignment.Left;
        _previousButton.VerticalAlignment = VerticalAlignment.Center;
        _previousButton.Margin = new Thickness(8, 0, 0, 0);
        _previousButton.Click += (_, _) => Navigate(-1);
        _nextButton = CreateIconButton("\uE76C", "下一张 (→)", 40, 16);
        _nextButton.HorizontalAlignment = HorizontalAlignment.Right;
        _nextButton.VerticalAlignment = VerticalAlignment.Center;
        _nextButton.Margin = new Thickness(0, 0, 8, 0);
        _nextButton.Click += (_, _) => Navigate(1);

        var viewport = new Grid { Background = null };
        viewport.Children.Add(_image);
        viewport.Children.Add(_errorText);
        viewport.Children.Add(_loadingRing);
        viewport.Children.Add(_previousButton);
        viewport.Children.Add(_nextButton);
        Grid.SetRow(viewport, 1);
        Children.Add(viewport);

        _statusText = new TextBlock
        {
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };
        _statusActionButton = new Button
        {
            FontSize = 12,
            Padding = new Thickness(8, 2, 8, 3),
            MinHeight = 24,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Visibility = Visibility.Collapsed
        };
        _statusActionButton.Click += (_, _) =>
        {
            Action? action = _statusAction;
            HideStatus();
            action?.Invoke();
        };
        var statusContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusContent.Children.Add(_statusText);
        statusContent.Children.Add(_statusActionButton);
        _statusToast = new Border
        {
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            Padding = new Thickness(12, 6, 12, 6),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 14),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = statusContent
        };
        viewport.Children.Add(_statusToast);

        _metaText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        _favoriteButton = CreateIconButton("\uE734", "收藏", 32, 14);
        _favoriteIcon = (_favoriteButton.Content as FontIcon)!;
        _favoriteButton.Click += OnFavoriteClick;

        _deleteButton = CreateIconButton("\uE74D", "删除截图 (Delete)", 32, 14);
        _deleteButton.Click += OnDeleteClick;

        _copyButton = CreateActionButton("复制图片", "\uE8C8", out _, out _);
        _copyButton.Click += OnCopyClick;

        _moreButton = CreateIconButton("\uE712", "更多操作", 32, 14);
        _moreButton.Flyout = CreateMoreFlyout();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(_favoriteButton);
        actions.Children.Add(_deleteButton);
        actions.Children.Add(_copyButton);
        actions.Children.Add(_moreButton);

        var footerGrid = new Grid { ColumnSpacing = 16 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_metaText, 0);
        Grid.SetColumn(actions, 1);
        footerGrid.Children.Add(_metaText);
        footerGrid.Children.Add(actions);

        var footer = new Border
        {
            Background = null,
            Padding = new Thickness(12, 8, 12, 10),
            Child = footerGrid
        };
        Grid.SetRow(footer, 2);
        Children.Add(footer);
        ApplyTheme();
    }

    private MenuFlyout CreateMoreFlyout()
    {
        var flyout = new MenuFlyout();

        var reassignItem = new MenuFlyoutItem
        {
            Text = "修改归属…",
            Icon = new FontIcon { Glyph = "\uE8EC" }
        };
        reassignItem.Click += OnReassignClick;
        flyout.Items.Add(reassignItem);

        var noteItem = new MenuFlyoutItem
        {
            Text = "编辑备注…",
            Icon = new FontIcon { Glyph = "\uE70F" }
        };
        noteItem.Click += OnNoteClick;
        flyout.Items.Add(noteItem);

        var locateItem = new MenuFlyoutItem
        {
            Text = "在文件管理器中显示",
            Icon = new FontIcon { Glyph = "\uE838" }
        };
        locateItem.Click += OnLocateClick;
        flyout.Items.Add(locateItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var restoreItem = new MenuFlyoutItem
        {
            Text = "移回原目录",
            Icon = new FontIcon { Glyph = "\uE7A7" }
        };
        restoreItem.Click += OnRestoreClick;
        flyout.Items.Add(restoreItem);

        var deleteItem = new MenuFlyoutItem
        {
            Text = "删除",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        deleteItem.Click += OnDeleteClick;
        flyout.Items.Add(deleteItem);

        return flyout;
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public void RefreshTheme()
    {
        ApplyTheme();
        if (IsOpen && CurrentRecord is { } record)
        {
            UpdateChrome(record);
        }
    }

    public async Task OpenAsync(
        IReadOnlyList<ScreenshotRecord> items,
        int index,
        AlbumSettings settings,
        IReadOnlyList<HostGameInfo> games)
    {
        if (items is null || items.Count == 0)
        {
            return;
        }

        _sessionVersion++;
        CancelLoad();
        _items = items.Select(static record => record.Clone()).ToList();
        _index = Math.Clamp(index, 0, _items.Count - 1);
        _settings = settings;
        _games = games ?? Array.Empty<HostGameInfo>();
        _actionInProgress = false;
        _hasMutations = false;
        _statusIsError = false;
        HideStatus();
        ApplyTheme();
        Visibility = Visibility.Visible;
        _closeButton.Focus(FocusState.Programmatic);
        await LoadCurrentAsync();
    }

    public void Close(bool notifyClosed = true)
    {
        if (!IsOpen)
        {
            return;
        }

        _sessionVersion++;
        CancelLoad();
        _actionInProgress = false;
        _items.Clear();
        _index = -1;
        _image.Source = null;
        _loadingRing.IsActive = false;
        _loadingRing.Visibility = Visibility.Collapsed;
        HideStatus();
        Visibility = Visibility.Collapsed;
        bool hasMutations = _hasMutations;
        _hasMutations = false;
        if (notifyClosed)
        {
            _closed(hasMutations);
        }
    }

    public bool Navigate(int delta)
    {
        if (!IsOpen || _items.Count == 0 || _actionInProgress)
        {
            return false;
        }

        int nextIndex = _index + delta;
        if (nextIndex < 0 || nextIndex >= _items.Count)
        {
            return false;
        }

        _index = nextIndex;
        _ = LoadCurrentAsync();
        return true;
    }

    public Task RequestDeleteAsync() => DeleteCurrentAsync();

    private ScreenshotRecord? CurrentRecord =>
        _index >= 0 && _index < _items.Count ? _items[_index] : null;

    private async Task LoadCurrentAsync()
    {
        CancelLoad();
        _loadCts = new CancellationTokenSource();
        CancellationToken ct = _loadCts.Token;
        long version = ++_loadVersion;
        ScreenshotRecord? record = CurrentRecord;
        if (record is null)
        {
            return;
        }

        UpdateChrome(record);
        _ = LoadHeaderCoverAsync(record, version, ct);
        _image.Source = null;
        _image.Visibility = Visibility.Collapsed;
        _errorText.Visibility = Visibility.Collapsed;
        _loadingRing.Visibility = Visibility.Visible;
        _loadingRing.IsActive = true;
        HideStatus();

        BitmapImage? bitmap = null;
        ThumbnailLoadStatus loadStatus = ThumbnailLoadStatus.Missing;
        string? fullPath = TryGetFullPath(record);
        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            try
            {
                ThumbnailLoadResult loadResult = await ThumbnailLoader.LoadWithStatusAsync(fullPath, 0, ct);
                bitmap = loadResult.Bitmap;
                loadStatus = loadResult.Status;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                bitmap = null;
                loadStatus = ThumbnailLoadStatus.InvalidImage;
            }
        }

        if (version != _loadVersion || !IsOpen || ct.IsCancellationRequested)
        {
            return;
        }

        _loadingRing.IsActive = false;
        _loadingRing.Visibility = Visibility.Collapsed;
        _image.Source = bitmap;
        _image.Visibility = bitmap is null ? Visibility.Collapsed : Visibility.Visible;
        if (bitmap is null)
        {
            _errorText.Text = loadStatus == ThumbnailLoadStatus.Missing
                ? "图片文件不存在（可能已被外部删除或移动）"
                : "无法加载图片（文件可能已损坏）";
        }
        _errorText.Visibility = bitmap is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadHeaderCoverAsync(ScreenshotRecord record, long version, CancellationToken ct)
    {
        _coverIconImage.Source = null;
        _coverIconImage.Visibility = Visibility.Collapsed;
        _coverIconFallback.Visibility = Visibility.Visible;

        string? coverPath = null;
        if (Guid.TryParse(record.GameUuid, out Guid uuid) && uuid != Guid.Empty)
        {
            HostGameInfo? game = _games.FirstOrDefault(candidate => candidate.Uuid == uuid);
            coverPath = game?.CoverImagePath;
        }

        if (string.IsNullOrWhiteSpace(coverPath))
        {
            return;
        }

        try
        {
            BitmapImage? cover = await ThumbnailLoader.LoadAsync(coverPath, 48, ct);
            if (version != _loadVersion || !IsOpen || ct.IsCancellationRequested || cover is null)
            {
                return;
            }

            _coverIconImage.Source = cover;
            _coverIconImage.Visibility = Visibility.Visible;
            _coverIconFallback.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Keep fallback icon cleanly.
        }
    }

    private void UpdateChrome(ScreenshotRecord record)
    {
        _gameTitle.Text = ResolveGameName(record);
        DateTime local = record.CapturedAt.LocalDateTime;
        string meta = $"截图时间：{local:yyyy年M月d日} @ {local:HH:mm} · {AlbumTheme.FormatFileSize(record.FileSize)}";
        if (!string.IsNullOrWhiteSpace(record.Note))
        {
            meta += $" · 备注：{record.Note.Trim()}";
        }

        _metaText.Text = meta;
        ToolTipService.SetToolTip(_metaText, string.IsNullOrWhiteSpace(record.Note) ? null : $"备注：{record.Note.Trim()}");
        _indexText.Text = $"{_index + 1} / {_items.Count}";

        UpdateFavoriteVisual(record);

        bool hasMultiple = _items.Count > 1;
        _previousButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        _nextButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        _previousButton.IsEnabled = _index > 0;
        _nextButton.IsEnabled = _index < _items.Count - 1;
    }

    private string ResolveGameName(ScreenshotRecord record)
    {
        if (Guid.TryParse(record.GameUuid, out Guid uuid) && uuid != Guid.Empty)
        {
            HostGameInfo? game = _games.FirstOrDefault(candidate => candidate.Uuid == uuid);
            if (game is not null && !string.IsNullOrWhiteSpace(game.DisplayName))
            {
                return game.DisplayName;
            }
        }

        if (!string.IsNullOrWhiteSpace(record.GameNameSnapshot))
        {
            return record.GameNameSnapshot;
        }

        return string.IsNullOrWhiteSpace(_settings.UnclassifiedFolderName)
            ? "未归类"
            : _settings.UnclassifiedFolderName;
    }

    private async void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record || Plugin.Archive is not { } archive)
        {
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
            bool next = !record.IsFavorite;
            (bool ok, string? error) = await archive.SetFavoriteAsync(record.Id, next);
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            if (!ok)
            {
                string message = error ?? "操作失败";
                ShowStatus($"收藏操作失败：{message}", true);
                _log(InfoBarSeverity.Warning, $"切换收藏失败: {message}");
                return;
            }

            record.IsFavorite = next;
            _hasMutations = true;
            if (CurrentRecord is { } activeRecord && string.Equals(activeRecord.Id, record.Id, StringComparison.Ordinal))
            {
                UpdateChrome(activeRecord);
            }
            ShowStatus(next ? "已收藏" : "已取消收藏");
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"收藏操作失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"切换收藏失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record)
        {
            return;
        }

        string? fullPath = TryGetFullPath(record);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            ShowStatus("图片文件不存在，无法复制", true);
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
            await CopyImageFileToClipboardAsync(fullPath);
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            ShowStatus("已复制到剪贴板");
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"复制失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"复制图片到剪贴板失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private async void OnReassignClick(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record || Plugin.Archive is not { } archive)
        {
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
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
                _showDialog,
                allowAllGames: false);
            if (picked is null || session != _sessionVersion || !IsOpen ||
                CurrentRecord is not { } activeRecord || activeRecord.Id != record.Id)
            {
                return;
            }

            string? oldPath = TryGetFullPath(activeRecord);
            (bool ok, string? error) = await archive.ReassignRecordAsync(
                activeRecord.Id,
                picked.SelectedGame,
                _settings);
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            if (!ok)
            {
                string message = error ?? "操作失败";
                ShowStatus($"修改归属失败：{message}", true);
                _log(InfoBarSeverity.Warning, $"修改截图归属失败: {message}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            ScreenshotRecord? updated = Plugin.Store.LoadIndex()
                .FirstOrDefault(candidate => string.Equals(candidate.Id, record.Id, StringComparison.Ordinal));
            if (updated is null)
            {
                ShowStatus("修改归属后未找到记录", true);
                return;
            }

            _games = games;
            int itemIndex = _items.FindIndex(candidate => string.Equals(candidate.Id, record.Id, StringComparison.Ordinal));
            if (itemIndex >= 0)
            {
                _items[itemIndex] = updated;
            }
            _hasMutations = true;

            string? newPath = TryGetFullPath(updated);
            if (!string.IsNullOrWhiteSpace(newPath))
            {
                ThumbnailLoader.InvalidatePath(newPath);
            }

            await LoadCurrentAsync();
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            ShowStatus($"已归属到：{picked.DisplayName}");
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"修改归属失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"修改截图归属失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private async void OnNoteClick(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record || Plugin.Archive is not { } archive)
        {
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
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

            ContentDialogResult result = await _showDialog(dialog);
            if (result == ContentDialogResult.None || session != _sessionVersion || !IsOpen ||
                CurrentRecord is not { } activeRecord || activeRecord.Id != record.Id)
            {
                return;
            }

            bool ok;
            string? error;
            if (result == ContentDialogResult.Secondary)
            {
                (ok, error) = await archive.SetNoteAsync(record.Id, null);
                if (session != _sessionVersion || !IsOpen)
                {
                    return;
                }

                if (!ok)
                {
                    string message = error ?? "操作失败";
                    ShowStatus($"保存备注失败：{message}", true);
                    _log(InfoBarSeverity.Warning, $"更新截图备注失败: {message}");
                    return;
                }

                activeRecord.Note = null;
                UpdateChrome(activeRecord);
                ShowStatus("备注已清空");
            }
            else
            {
                string text = noteBox.Text ?? string.Empty;
                (ok, error) = await archive.SetNoteAsync(record.Id, text);
                if (session != _sessionVersion || !IsOpen)
                {
                    return;
                }

                if (!ok)
                {
                    string message = error ?? "操作失败";
                    ShowStatus($"保存备注失败：{message}", true);
                    _log(InfoBarSeverity.Warning, $"更新截图备注失败: {message}");
                    return;
                }

                activeRecord.Note = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                UpdateChrome(activeRecord);
                ShowStatus("备注已更新");
            }

            _hasMutations = true;
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"保存备注失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"更新截图备注失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private void OnLocateClick(object sender, RoutedEventArgs e)
    {
        if (CurrentRecord is not { } record)
        {
            return;
        }

        string? fullPath = TryGetFullPath(record);
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            string? parentDir = string.IsNullOrWhiteSpace(fullPath) ? null : Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
            {
                string dirToOpen = parentDir;
                ShowStatus(
                    "图片文件不存在（可能已被外部删除或移动）",
                    isError: true,
                    actionLabel: "打开所在目录",
                    onAction: () =>
                    {
                        try
                        {
                            Process.Start("explorer.exe", $"\"{dirToOpen}\"");
                        }
                        catch (Exception ex)
                        {
                            ShowStatus($"打开所在目录失败：{ex.Message}", true);
                            _log(InfoBarSeverity.Warning, $"打开截图目录失败: {ex.Message}");
                        }
                    });
            }
            else
            {
                ShowStatus("图片文件及所在目录均不存在", true);
            }

            return;
        }

        try
        {
            Process.Start("explorer.exe", $"/select,\"{fullPath}\"");
        }
        catch (Exception ex)
        {
            ShowStatus($"定位文件失败：{ex.Message}", true);
            _log(InfoBarSeverity.Warning, $"定位截图文件失败: {ex.Message}");
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        _ = DeleteCurrentAsync();
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        _ = RestoreCurrentAsync();
    }

    private async Task RestoreCurrentAsync()
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record || Plugin.Archive is not { } archive)
        {
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
            string? oldPath = TryGetFullPath(record);
            (bool restored, _, string? error) =
                await archive.RestoreRecordToSourceAsync(record.Id, _settings, addToIgnoredHistory: true);
            if (session != _sessionVersion || !IsOpen ||
                CurrentRecord is not { } activeRecord || activeRecord.Id != record.Id)
            {
                return;
            }

            if (!restored)
            {
                string message = error ?? "未知错误";
                ShowStatus($"移回原目录失败：{message}", true);
                _log(InfoBarSeverity.Warning, $"移回原目录失败: {message}");
                return;
            }

            _hasMutations = true;
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            int removedIndex = _items.FindIndex(candidate => string.Equals(candidate.Id, activeRecord.Id, StringComparison.Ordinal));
            if (removedIndex >= 0)
            {
                _items.RemoveAt(removedIndex);
                if (removedIndex < _index)
                {
                    _index--;
                }
            }

            if (_items.Count == 0)
            {
                Close();
                return;
            }

            _index = Math.Clamp(_index, 0, _items.Count - 1);
            await LoadCurrentAsync();
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            ShowStatus("已移回原目录");
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"移回原目录失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"移回原目录失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private async Task DeleteCurrentAsync()
    {
        if (!IsOpen || _actionInProgress || CurrentRecord is not { } record || Plugin.Archive is not { } archive)
        {
            return;
        }

        long session = _sessionVersion;
        _actionInProgress = true;
        try
        {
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

            ContentDialogResult result = await _showDialog(dialog);
            if (result != ContentDialogResult.Primary || session != _sessionVersion || !IsOpen ||
                CurrentRecord is not { } activeRecord || activeRecord.Id != record.Id)
            {
                return;
            }

            string? oldPath = TryGetFullPath(activeRecord);
            bool deletePhysical = deleteFileCheck.IsChecked == true;
            (bool ok, string? error) = await archive.DeleteRecordAsync(
                activeRecord.Id,
                deletePhysical,
                _settings);
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            if (!ok)
            {
                string message = error ?? "操作失败";
                ShowStatus($"删除失败：{message}", true);
                _log(InfoBarSeverity.Warning, $"删除截图失败: {message}");
                return;
            }

            _hasMutations = true;
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                ThumbnailLoader.InvalidatePath(oldPath);
            }

            int removedIndex = _items.FindIndex(candidate => string.Equals(candidate.Id, activeRecord.Id, StringComparison.Ordinal));
            if (removedIndex >= 0)
            {
                _items.RemoveAt(removedIndex);
                if (removedIndex < _index)
                {
                    _index--;
                }
            }

            if (_items.Count == 0)
            {
                Close();
                return;
            }

            _index = Math.Clamp(_index, 0, _items.Count - 1);
            await LoadCurrentAsync();
            if (session != _sessionVersion || !IsOpen)
            {
                return;
            }

            ShowStatus(deletePhysical ? "已删除截图及文件" : "已从相册移除截图");
        }
        catch (Exception ex)
        {
            if (session == _sessionVersion && IsOpen)
            {
                ShowStatus($"删除失败：{ex.Message}", true);
            }
            _log(InfoBarSeverity.Warning, $"删除截图失败: {ex.Message}");
        }
        finally
        {
            if (session == _sessionVersion)
            {
                _actionInProgress = false;
            }
        }
    }

    private void ShowStatus(string text, bool isError = false, string? actionLabel = null, Action? onAction = null)
    {
        _statusText.Text = text;
        _statusIsError = isError;
        bool hasAction = !string.IsNullOrWhiteSpace(actionLabel) && onAction is not null;
        _statusAction = hasAction ? onAction : null;
        _statusActionButton.Content = hasAction ? actionLabel : string.Empty;
        _statusActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        _statusToast.IsHitTestVisible = hasAction;
        ApplyStatusBrush();
        _statusToast.Visibility = Visibility.Visible;
        RestartStatusTimer(hasAction ? 5500 : 2200);
    }

    private void HideStatus()
    {
        CancelStatusTimer();
        _statusToast.Visibility = Visibility.Collapsed;
        _statusToast.IsHitTestVisible = false;
        _statusText.Text = string.Empty;
        _statusAction = null;
        _statusActionButton.Visibility = Visibility.Collapsed;
        _statusIsError = false;
    }

    private void RestartStatusTimer(int durationMilliseconds = 2200)
    {
        CancelStatusTimer();
        var cts = new CancellationTokenSource();
        _statusCts = cts;
        _ = AutoHideStatusAsync(cts, durationMilliseconds);
    }

    private async Task AutoHideStatusAsync(CancellationTokenSource cts, int durationMilliseconds)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(durationMilliseconds), cts.Token);
            if (!ReferenceEquals(_statusCts, cts) || cts.IsCancellationRequested)
            {
                return;
            }

            _statusCts = null;
            _statusToast.Visibility = Visibility.Collapsed;
            _statusToast.IsHitTestVisible = false;
            _statusText.Text = string.Empty;
            _statusAction = null;
            _statusActionButton.Visibility = Visibility.Collapsed;
            _statusIsError = false;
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

    private void CancelStatusTimer()
    {
        CancellationTokenSource? cts = _statusCts;
        if (cts is null)
        {
            return;
        }

        _statusCts = null;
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

    internal static async Task CopyImageFileToClipboardAsync(string fullPath)
    {
        StorageFile storageFile = await StorageFile.GetFileFromPathAsync(fullPath);
        var package = new DataPackage
        {
            RequestedOperation = DataPackageOperation.Copy
        };
        package.SetBitmap(RandomAccessStreamReference.CreateFromFile(storageFile));
        package.SetStorageItems(new[] { storageFile });
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    private string? TryGetFullPath(ScreenshotRecord record)
    {
        return ScreenshotArchiveService.ResolveArchiveFilePath(_settings.ArchiveRoot, record.RelativePath);
    }

    private void CancelLoad()
    {
        _loadVersion++;
        if (_loadCts is null)
        {
            return;
        }

        try
        {
            _loadCts.Cancel();
            _loadCts.Dispose();
        }
        catch
        {
        }
        finally
        {
            _loadCts = null;
        }
    }

    private void ApplyTheme()
    {
        Brush primary = AlbumTheme.GetBrush(null, AlbumTheme.Primary);
        Brush secondary = AlbumTheme.GetBrush(null, AlbumTheme.Secondary);
        Brush surface = AlbumTheme.GetBrush(null, AlbumTheme.Surface);
        Brush stroke = AlbumTheme.GetBrush(null, AlbumTheme.Stroke);

        _gameTitle.Foreground = primary;
        _metaText.Foreground = secondary;
        _indexText.Foreground = secondary;
        _errorText.Foreground = secondary;
        _loadingRing.Foreground = primary;
        _coverIconFallback.Foreground = secondary;
        _coverIconHost.Background = surface;
        _statusToast.Background = AlbumTheme.GetBrush(null, AlbumTheme.CardBackground);
        _statusToast.BorderBrush = stroke;

        StyleFluentButton(_closeButton, AlbumTheme.ControlCornerRadius, filled: false);
        StyleFluentButton(_previousButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_nextButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_favoriteButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_copyButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_deleteButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_moreButton, AlbumTheme.ControlCornerRadius, filled: true);
        StyleFluentButton(_statusActionButton, AlbumTheme.ControlCornerRadius, filled: true);

        SetButtonForeground(_closeButton, secondary);
        SetButtonForeground(_previousButton, primary);
        SetButtonForeground(_nextButton, primary);
        SetButtonForeground(_favoriteButton, primary);
        SetButtonForeground(_copyButton, primary);
        SetButtonForeground(_deleteButton, ResolveDangerBrush());
        SetButtonForeground(_moreButton, primary);
        SetButtonForeground(_statusActionButton, primary);

        ApplyStatusBrush();
    }

    private void UpdateFavoriteVisual(ScreenshotRecord record)
    {
        _favoriteIcon.Glyph = record.IsFavorite ? "\uE735" : "\uE734";
        ToolTipService.SetToolTip(_favoriteButton, record.IsFavorite ? "取消收藏" : "收藏");
        if (record.IsFavorite)
        {
            Color favorite = ResolveFavoriteColor();
            var favoriteBrush = new SolidColorBrush(favorite);
            var favoriteBackground = new SolidColorBrush(Color.FromArgb(46, favorite.R, favorite.G, favorite.B));
            var favoriteBorder = new SolidColorBrush(Color.FromArgb(110, favorite.R, favorite.G, favorite.B));
            _favoriteButton.Background = favoriteBackground;
            _favoriteButton.BorderBrush = favoriteBorder;
            AlbumTheme.SetResourceBrush(_favoriteButton, "ButtonBackground", favoriteBackground);
            AlbumTheme.SetResourceBrush(_favoriteButton, "ButtonBorderBrush", favoriteBorder);
            SetButtonForeground(_favoriteButton, favoriteBrush);
        }
        else
        {
            StyleFluentButton(_favoriteButton, AlbumTheme.ControlCornerRadius, filled: true);
            SetButtonForeground(_favoriteButton, AlbumTheme.GetBrush(null, AlbumTheme.Primary));
        }
    }

    private static void StyleFluentButton(Button button, double cornerRadius, bool filled)
    {
        AlbumTheme.StyleSubtleButton(button, cornerRadius);
        Brush background = filled
            ? AlbumTheme.GetBrush(null, AlbumTheme.Subtle)
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Brush border = filled
            ? AlbumTheme.GetBrush(null, AlbumTheme.Stroke)
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Background = background;
        button.BorderBrush = border;
        button.BorderThickness = filled ? new Thickness(1) : new Thickness(0);
        AlbumTheme.SetResourceBrush(button, "ButtonBackground", background);
        AlbumTheme.SetResourceBrush(button, "ButtonBorderBrush", border);
        if (filled)
        {
            AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPointerOver", border);
            AlbumTheme.SetResourceBrush(button, "ButtonBorderBrushPressed", border);
        }
    }

    private static void SetButtonForeground(Button button, Brush brush)
    {
        button.Foreground = brush;
        AlbumTheme.SetResourceBrush(button, "ButtonForeground", brush);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPointerOver", brush);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundPressed", brush);
        AlbumTheme.SetResourceBrush(button, "ButtonForegroundDisabled", AlbumTheme.GetBrush(null, AlbumTheme.Muted));
        ApplyContentForeground(button.Content, brush);
    }

    private static void ApplyContentForeground(object? content, Brush brush)
    {
        switch (content)
        {
            case FontIcon icon:
                icon.Foreground = brush;
                break;
            case TextBlock textBlock:
                textBlock.Foreground = brush;
                break;
            case Panel panel:
                foreach (UIElement child in panel.Children)
                {
                    ApplyContentForeground(child, brush);
                }
                break;
        }
    }

    private static Color ResolveFavoriteColor() =>
        AlbumTheme.CurrentTheme == ElementTheme.Light
            ? Color.FromArgb(255, 161, 98, 7)
            : Color.FromArgb(255, 251, 191, 36);

    private static Brush ResolveDangerBrush() => new SolidColorBrush(
        AlbumTheme.CurrentTheme == ElementTheme.Light
            ? Color.FromArgb(255, 185, 28, 28)
            : Color.FromArgb(255, 255, 154, 154));

    private void ApplyStatusBrush()
    {
        _statusText.Foreground = _statusIsError
            ? ResolveDangerBrush()
            : AlbumTheme.GetBrush(null, AlbumTheme.Secondary);
    }

    private static Button CreateIconButton(string glyph, string tooltip, double size, double iconSize = 14)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = iconSize },
            Width = size,
            Height = size,
            MinWidth = size,
            MinHeight = size,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(button, tooltip);
        return button;
    }

    private static Button CreateActionButton(string label, string glyph, out FontIcon icon, out TextBlock text)
    {
        icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        text = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(icon);
        content.Children.Add(text);
        return new Button
        {
            Content = content,
            Height = 32,
            Padding = new Thickness(12, 0, 12, 1),
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(AlbumTheme.ControlCornerRadius),
            VerticalAlignment = VerticalAlignment.Center
        };
    }
}
