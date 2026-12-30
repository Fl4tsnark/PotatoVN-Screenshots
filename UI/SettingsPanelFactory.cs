using System.Diagnostics;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Services;
using PotatoVN.ScreenshotAlbum.Storage;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PotatoVN.ScreenshotAlbum.UI;

internal static class SettingsPanelFactory
{
    public static FrameworkElement Create(
        AlbumStore store,
        Action<InfoBarSeverity, string> log)
    {
        AlbumSettings settings = store.LoadSettings();
        var cards = new List<Border>();
        var root = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 6)
        };

        ElementTheme ResolveTheme() => root.ActualTheme is ElementTheme.Dark or ElementTheme.Light
            ? root.ActualTheme
            : (Application.Current?.RequestedTheme == ApplicationTheme.Light ? ElementTheme.Light : ElementTheme.Dark);

        string ResolveWatchPath()
        {
            try
            {
                string resolved = store.ResolveWatchDirectory(settings);
                return string.IsNullOrWhiteSpace(resolved) ? "未检测到截图目录" : resolved;
            }
            catch (Exception ex)
            {
                return $"无法解析目录：{ex.Message}";
            }
        }

        var autoArchiveToggle = new ToggleSwitch
        {
            IsOn = settings.AutoArchiveEnabled,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        (Border autoArchiveCard, TextBlock autoArchiveDescription) = CreateSettingCard(
            "自动归档",
            string.Empty,
            autoArchiveToggle,
            selectableDescription: true);
        cards.Add(autoArchiveCard);
        root.Children.Add(autoArchiveCard);

        Button browseArchiveRootButton = CreateInlineButton("更改…");
        Button openArchiveRootButton = CreateInlineButton("打开");
        var archiveRootButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        archiveRootButtons.Children.Add(browseArchiveRootButton);
        archiveRootButtons.Children.Add(openArchiveRootButton);
        (Border archiveRootCard, TextBlock archiveRootDescription) = CreateSettingCard(
            "归档目录",
            settings.ArchiveRoot,
            archiveRootButtons,
            selectableDescription: true);
        cards.Add(archiveRootCard);
        root.Children.Add(archiveRootCard);

        var capturePresetCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var magpieOnlyItem = new ComboBoxItem
        {
            Content = "Magpie",
            Tag = CapturePresets.MagpieOnly
        };
        var combinedPresetItem = new ComboBoxItem
        {
            Content = "全部截图",
            Tag = CapturePresets.MagpieAndWindowsInGame
        };
        capturePresetCombo.Items.Add(magpieOnlyItem);
        capturePresetCombo.Items.Add(combinedPresetItem);
        ComboBoxItem? customPresetItem = null;
        if (string.Equals(settings.CapturePreset, CapturePresets.Custom, StringComparison.OrdinalIgnoreCase))
        {
            customPresetItem = new ComboBoxItem
            {
                Content = "自定义通配符",
                Tag = CapturePresets.Custom
            };
            capturePresetCombo.Items.Add(customPresetItem);
        }

        capturePresetCombo.SelectedItem = settings.CapturePreset switch
        {
            CapturePresets.MagpieAndWindowsInGame => combinedPresetItem,
            CapturePresets.Custom when customPresetItem is not null => customPresetItem,
            _ => magpieOnlyItem
        };
        (Border capturePresetCard, TextBlock capturePresetDescription) = CreateSettingCard(
            "截图来源",
            string.Empty,
            capturePresetCombo);
        cards.Add(capturePresetCard);
        root.Children.Add(capturePresetCard);

        var modeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var moveModeItem = new ComboBoxItem
        {
            Content = "移动文件",
            Tag = AlbumSettings.ArchiveModeMove
        };
        var copyModeItem = new ComboBoxItem
        {
            Content = "复制文件",
            Tag = AlbumSettings.ArchiveModeCopy
        };
        modeCombo.Items.Add(moveModeItem);
        modeCombo.Items.Add(copyModeItem);
        modeCombo.SelectedItem = settings.IsMoveMode ? moveModeItem : copyModeItem;
        (Border archiveModeCard, _) = CreateSettingCard(
            "归档方式",
            "移动不保留原图，复制保留原图",
            modeCombo);
        cards.Add(archiveModeCard);
        root.Children.Add(archiveModeCard);

        void SyncPresetComboWidth()
        {
            double width = modeCombo.ActualWidth;
            if (width > 0 && Math.Abs(capturePresetCombo.MinWidth - width) > 0.5)
            {
                capturePresetCombo.MinWidth = width;
            }
        }

        modeCombo.SizeChanged += (_, _) => SyncPresetComboWidth();
        modeCombo.Loaded += (_, _) => SyncPresetComboWidth();

        // Collapsed advanced section: keeps common settings uncluttered while preserving power controls.
        Button browseWatchButton = CreateInlineButton("更改…");
        Button resetWatchButton = CreateInlineButton("自动");
        Button openWatchButton = CreateInlineButton("打开");
        ToolTipService.SetToolTip(resetWatchButton, "恢复自动读取 Magpie 配置或系统屏幕截图目录");
        var watchButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        watchButtons.Children.Add(browseWatchButton);
        watchButtons.Children.Add(resetWatchButton);
        watchButtons.Children.Add(openWatchButton);
        (Grid watchRow, TextBlock watchDescription) = CreateAdvancedRow(
            "截图监视目录",
            string.Empty,
            watchButtons,
            selectableDescription: true);

        Button pruneButton = CreateInlineButton("清理失联索引");
        Button openDataButton = CreateInlineButton("打开");
        var maintenanceButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        maintenanceButtons.Children.Add(pruneButton);
        maintenanceButtons.Children.Add(openDataButton);
        string defaultMaintenanceText = $"数据目录：{store.DataDirectory}";
        (Grid maintenanceRow, TextBlock maintenanceDescription) = CreateAdvancedRow(
            "索引与数据",
            defaultMaintenanceText,
            maintenanceButtons,
            selectableDescription: true);

        var advancedDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 8)
        };
        var advancedContent = new StackPanel { Spacing = 0 };
        watchRow.Margin = new Thickness(0, 0, 35, 0);
        maintenanceRow.Margin = new Thickness(0, 0, 35, 0);
        advancedContent.Children.Add(watchRow);
        advancedContent.Children.Add(advancedDivider);
        advancedContent.Children.Add(maintenanceRow);

        var advancedExpander = new Expander
        {
            Header = new TextBlock
            {
                Text = "高级选项",
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            },
            Content = advancedContent,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(15, 10, 15, 10)
        };
        root.Children.Add(advancedExpander);

        void ApplyCardTheme()
        {
            ElementTheme theme = ResolveTheme();
            foreach (Border card in cards)
            {
                card.Background = AlbumTheme.GetBrush(theme, AlbumTheme.Layer);
                card.BorderBrush = AlbumTheme.GetBrush(theme, AlbumTheme.Stroke);
            }

            advancedExpander.Background = AlbumTheme.GetBrush(theme, AlbumTheme.Layer);
            advancedExpander.BorderBrush = AlbumTheme.GetBrush(theme, AlbumTheme.Stroke);
            advancedDivider.Background = AlbumTheme.GetBrush(theme, AlbumTheme.Stroke);
        }

        void RefreshDescriptions()
        {
            int archivedCount = 0;
            try
            {
                archivedCount = store.LoadIndex().Count;
            }
            catch
            {
                archivedCount = 0;
            }

            ScreenshotWatcherService? watcher = Plugin.Watcher;
            if (!settings.AutoArchiveEnabled)
            {
                autoArchiveDescription.Text = $"已关闭，仍可在「截图」页手动整理 · 已归档 {archivedCount} 张";
            }
            else if (watcher is { IsWatching: true } && !string.IsNullOrWhiteSpace(watcher.CurrentWatchDirectory))
            {
                autoArchiveDescription.Text = $"正在监视：{watcher.CurrentWatchDirectory} · 已归档 {archivedCount} 张";
            }
            else
            {
                autoArchiveDescription.Text = $"自动将游玩期间的新截图归档到当前游戏 · 已归档 {archivedCount} 张";
            }

            archiveRootDescription.Text = settings.ArchiveRoot;

            capturePresetCombo.IsEnabled = settings.AutoArchiveEnabled;
            capturePresetDescription.Text = !settings.AutoArchiveEnabled
                ? "自动归档已关闭，开启后生效"
                : settings.CapturePreset switch
                {
                    CapturePresets.MagpieAndWindowsInGame =>
                        "游戏运行时，归档监视目录下的全部截图",
                    CapturePresets.Custom =>
                        $"自定义规则：{settings.FileNamePatterns}",
                    _ =>
                        "仅归档 Magpie 截图，不影响其他截图"
                };

            bool isAutoWatch = string.IsNullOrWhiteSpace(settings.WatchDirectory);
            resetWatchButton.IsEnabled = !isAutoWatch;
            watchDescription.Text = isAutoWatch
                ? $"自动识别：{ResolveWatchPath()}"
                : $"自定义：{ResolveWatchPath()}";
        }

        void UpdateAndApply(Action<AlbumSettings> mutator)
        {
            try
            {
                settings = Plugin.UpdateSettings(mutator);
            }
            catch (Exception ex)
            {
                log(InfoBarSeverity.Warning, $"保存截图管理设置失败: {ex.Message}");
            }

            RefreshDescriptions();
        }

        autoArchiveToggle.Toggled += (_, _) =>
        {
            if (settings.AutoArchiveEnabled == autoArchiveToggle.IsOn)
            {
                return;
            }

            bool nextValue = autoArchiveToggle.IsOn;
            UpdateAndApply(s => s.AutoArchiveEnabled = nextValue);
        };

        browseArchiveRootButton.Click += async (_, _) =>
        {
            string? picked = await PickFolderAsync(log);
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            try
            {
                string fullPath = Path.GetFullPath(picked);
                Directory.CreateDirectory(fullPath);
                UpdateAndApply(s => s.ArchiveRoot = fullPath);
            }
            catch (Exception ex)
            {
                log(InfoBarSeverity.Warning, $"更改归档目录失败: {ex.Message}");
            }
        };
        openArchiveRootButton.Click += (_, _) => OpenDirectory(settings.ArchiveRoot, createIfMissing: true, log);

        capturePresetCombo.SelectionChanged += (_, _) =>
        {
            if (capturePresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset })
            {
                return;
            }

            string normalized = preset switch
            {
                CapturePresets.MagpieAndWindowsInGame => CapturePresets.MagpieAndWindowsInGame,
                CapturePresets.Custom => CapturePresets.Custom,
                _ => CapturePresets.MagpieOnly
            };
            if (string.Equals(settings.CapturePreset, normalized, StringComparison.Ordinal))
            {
                return;
            }

            UpdateAndApply(s => s.CapturePreset = normalized);
        };

        modeCombo.SelectionChanged += (_, _) =>
        {
            if (modeCombo.SelectedItem is not ComboBoxItem { Tag: string mode })
            {
                return;
            }

            string normalized = string.Equals(mode, AlbumSettings.ArchiveModeCopy, StringComparison.OrdinalIgnoreCase)
                ? AlbumSettings.ArchiveModeCopy
                : AlbumSettings.ArchiveModeMove;
            if (string.Equals(settings.ArchiveMode, normalized, StringComparison.Ordinal))
            {
                return;
            }

            UpdateAndApply(s => s.ArchiveMode = normalized);
        };

        browseWatchButton.Click += async (_, _) =>
        {
            string? picked = await PickFolderAsync(log);
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            try
            {
                string fullPath = Path.GetFullPath(picked);
                UpdateAndApply(s => s.WatchDirectory = fullPath);
            }
            catch (Exception ex)
            {
                log(InfoBarSeverity.Warning, $"设置监视目录失败: {ex.Message}");
            }
        };
        resetWatchButton.Click += (_, _) =>
        {
            UpdateAndApply(s => s.WatchDirectory = null);
        };
        openWatchButton.Click += (_, _) =>
        {
            string resolved = ResolveWatchPath();
            if (!Directory.Exists(resolved))
            {
                log(InfoBarSeverity.Warning, $"监视目录尚不存在: {resolved}");
                return;
            }

            OpenDirectory(resolved, createIfMissing: false, log);
        };

        CancellationTokenSource? maintenanceResetCts = null;

        void CancelMaintenanceReset()
        {
            if (maintenanceResetCts is not null)
            {
                try
                {
                    maintenanceResetCts.Cancel();
                }
                catch
                {
                }

                maintenanceResetCts.Dispose();
                maintenanceResetCts = null;
            }
        }

        async Task ResetMaintenanceDescriptionAfterDelayAsync(CancellationTokenSource cts, int durationMs)
        {
            try
            {
                await Task.Delay(durationMs, cts.Token);
                if (!cts.IsCancellationRequested && root.IsLoaded)
                {
                    maintenanceDescription.Text = defaultMaintenanceText;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                if (ReferenceEquals(maintenanceResetCts, cts))
                {
                    maintenanceResetCts = null;
                }

                cts.Dispose();
            }
        }

        void ShowTransientMaintenanceStatus(string statusText, int durationMs = 4000)
        {
            CancelMaintenanceReset();
            maintenanceDescription.Text = statusText;
            var cts = new CancellationTokenSource();
            maintenanceResetCts = cts;
            _ = ResetMaintenanceDescriptionAfterDelayAsync(cts, durationMs);
        }

        openDataButton.Click += (_, _) => OpenDirectory(store.DataDirectory, createIfMissing: true, log);
        pruneButton.Click += async (_, _) =>
        {
            CancelMaintenanceReset();
            pruneButton.IsEnabled = false;
            try
            {
                int missingCount = await Task.Run(() => store.CountMissingFiles(settings.ArchiveRoot));
                if (missingCount == 0)
                {
                    ShowTransientMaintenanceStatus($"索引完整，无需清理 · {store.DataDirectory}");
                    return;
                }

                var dialog = new ContentDialog
                {
                    Title = "清理失联索引",
                    Content = $"检测到 {missingCount} 条索引记录对应的截图文件当前不存在（若存放在移动硬盘，请先确认已连接）。\n\n确认从相册索引中移除这些失联记录吗？此操作不会删除任何现存图片文件。",
                    PrimaryButtonText = $"清理 {missingCount} 条",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (root.XamlRoot is { } xamlRoot)
                {
                    dialog.XamlRoot = xamlRoot;
                }

                dialog.RequestedTheme = ResolveTheme();
                Style? dialogStyle = AlbumTheme.ResolveContentDialogStyle();
                if (dialogStyle is not null)
                {
                    dialog.Style = dialogStyle;
                }

                ContentDialogResult result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary)
                {
                    return;
                }

                int removed = await Task.Run(() => store.PruneMissingFiles(settings.ArchiveRoot));
                ScreenshotAlbumPage.InvalidateCache();
                ThumbnailLoader.Clear();
                ShowTransientMaintenanceStatus(removed > 0
                    ? $"已清理 {removed} 条失联记录 · {store.DataDirectory}"
                    : $"索引完整，无需清理 · {store.DataDirectory}");
                RefreshDescriptions();
            }
            catch (Exception ex)
            {
                ShowTransientMaintenanceStatus($"清理失败：{ex.Message}", durationMs: 6000);
                log(InfoBarSeverity.Warning, $"清理失联索引失败: {ex.Message}");
            }
            finally
            {
                pruneButton.IsEnabled = true;
            }
        };

        RefreshDescriptions();
        ApplyCardTheme();
        root.Loaded += (_, _) => ApplyCardTheme();
        root.ActualThemeChanged += (_, _) => ApplyCardTheme();
        root.Unloaded += (_, _) => CancelMaintenanceReset();
        return root;
    }

    private static (Border Card, TextBlock Description) CreateSettingCard(
        string title,
        string description,
        FrameworkElement rightControl,
        bool selectableDescription = false)
    {
        ElementTheme initialTheme = Application.Current?.RequestedTheme == ApplicationTheme.Light
            ? ElementTheme.Light
            : ElementTheme.Dark;
        (Grid grid, TextBlock descriptionBlock) = CreateAdvancedRow(
            title,
            description,
            rightControl,
            selectableDescription);

        var card = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = AlbumTheme.GetBrush(initialTheme, AlbumTheme.Layer),
            BorderBrush = AlbumTheme.GetBrush(initialTheme, AlbumTheme.Stroke),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15, 12, 50, 12),
            Child = grid
        };
        return (card, descriptionBlock);
    }

    private static (Grid Row, TextBlock Description) CreateAdvancedRow(
        string title,
        string description,
        FrameworkElement rightControl,
        bool selectableDescription = false)
    {
        var descriptionBlock = new TextBlock
        {
            Text = description,
            FontSize = 12,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = selectableDescription
        };
        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });
        textStack.Children.Add(descriptionBlock);

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(textStack, 0);
        Grid.SetColumn(rightControl, 1);
        grid.Children.Add(textStack);
        grid.Children.Add(rightControl);

        rightControl.VerticalAlignment = VerticalAlignment.Center;
        rightControl.HorizontalAlignment = HorizontalAlignment.Right;
        return (grid, descriptionBlock);
    }

    private static Button CreateInlineButton(string label) => new()
    {
        Content = label,
        Height = 32,
        Padding = new Thickness(12, 0, 12, 1),
        MinWidth = 0,
        VerticalContentAlignment = VerticalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static async Task<string?> PickFolderAsync(Action<InfoBarSeverity, string> log)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add("*");
            Window? window = Plugin.HostApi?.GetMainWindow();
            if (window is null)
            {
                throw new InvalidOperationException("无法获取 PotatoVN 主窗口");
            }

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            log(InfoBarSeverity.Warning, $"选择文件夹失败: {ex.Message}");
            return null;
        }
    }

    private static void OpenDirectory(
        string? directory,
        bool createIfMissing,
        Action<InfoBarSeverity, string> log)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                log(InfoBarSeverity.Warning, "目录路径为空，无法打开。");
                return;
            }

            string expanded = Environment.ExpandEnvironmentVariables(directory.Trim());
            if (createIfMissing)
            {
                Directory.CreateDirectory(expanded);
            }

            if (!Directory.Exists(expanded))
            {
                log(InfoBarSeverity.Warning, $"目录不存在: {expanded}");
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = expanded,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            log(InfoBarSeverity.Warning, $"打开目录失败: {ex.Message}");
        }
    }
}
