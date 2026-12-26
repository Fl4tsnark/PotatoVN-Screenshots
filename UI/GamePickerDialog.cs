using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;
using Windows.System;

namespace PotatoVN.ScreenshotAlbum.UI;

internal sealed record GamePickResult(
    Guid? Uuid,
    HostGameInfo? SelectedGame,
    string DisplayName,
    bool IsUnclassified,
    bool IsAllGames = false);

internal static class GamePickerDialog
{
    public static async Task<GamePickResult?> ShowAsync(
        string title,
        IReadOnlyList<HostGameInfo> games,
        Guid? selectedUuid,
        bool allowUnclassified,
        Func<ContentDialog, Task<ContentDialogResult>> showDialogAsync,
        bool allowAllGames = true,
        bool singleClickConfirm = true)
    {
        var options = new List<PickerOption>();
        if (allowAllGames)
        {
            options.Add(new PickerOption(
                null,
                null,
                "全部游戏",
                "全部游戏 所有游戏 all games",
                false,
                true,
                null));
        }

        if (allowUnclassified)
        {
            options.Add(new PickerOption(
                null,
                null,
                "_未归类（放入未归类文件夹）",
                "未归类 未分类 _未归类 unclassified",
                true,
                false,
                null));
        }

        IEnumerable<HostGameInfo> orderedGames = (games ?? Array.Empty<HostGameInfo>())
            .Where(static game => game is not null && game.Uuid != Guid.Empty)
            .GroupBy(static game => game.Uuid)
            .Select(static group => group.First())
            .OrderBy(static game => game.LastPlayedAt.HasValue ? 0 : 1)
            .ThenByDescending(static game => game.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenBy(static game => game.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static game => game.Uuid);

        foreach (HostGameInfo game in orderedGames)
        {
            string searchBlob = $"{game.DisplayName} {game.ChineseName} {game.OriginalName}";
            options.Add(new PickerOption(
                game.Uuid,
                game,
                game.DisplayName,
                searchBlob,
                false,
                false,
                FormatRecentPlayHint(game.LastPlayedAt)));
        }

        var searchBox = new TextBox
        {
            PlaceholderText = "搜索游戏名…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var listView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            MinHeight = 220,
            MaxHeight = 300,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var emptyText = new TextBlock
        {
            Text = "没有找到匹配的游戏",
            FontSize = 13,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var listHost = new Grid { Height = 300 };
        listHost.Children.Add(listView);
        listHost.Children.Add(emptyText);

        var content = new StackPanel
        {
            Spacing = 10,
            Width = 420
        };
        content.Children.Add(searchBox);
        content.Children.Add(listHost);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        bool suppressSelection = false;
        PickerOption? confirmedOption = null;
        PickerOption? topVisibleOption = null;
        PickerOption? lastClickedOption = null;
        DateTimeOffset lastClickAt = DateTimeOffset.MinValue;
        CancellationTokenSource? searchDebounceCts = null;
        bool dialogClosed = false;

        void CancelSearchDebounce()
        {
            CancellationTokenSource? cts = searchDebounceCts;
            searchDebounceCts = null;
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

        PickerOption? SelectedOption() =>
            listView.SelectedItem is ListViewItem { Tag: PickerOption option } ? option : null;

        void Confirm(PickerOption? option)
        {
            if (option is null)
            {
                return;
            }

            confirmedOption = option;
            dialog.Hide();
        }

        void UpdatePrimaryState()
        {
            dialog.IsPrimaryButtonEnabled = SelectedOption() is not null;
        }

        void Populate(string? rawQuery)
        {
            string query = rawQuery?.Trim() ?? string.Empty;
            suppressSelection = true;
            listView.Items.Clear();
            ListViewItem? itemToSelect = null;
            ListViewItem? firstItem = null;
            topVisibleOption = null;

            foreach (PickerOption option in options)
            {
                if (query.Length > 0 && !option.SearchBlob.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var optionContent = new Grid { ColumnSpacing = 12 };
                optionContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                optionContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var labelBlock = new TextBlock
                {
                    Text = option.Label,
                    FontSize = 13,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                optionContent.Children.Add(labelBlock);
                if (!string.IsNullOrWhiteSpace(option.RecentHint))
                {
                    var hintBlock = new TextBlock
                    {
                        Text = option.RecentHint,
                        FontSize = 11,
                        Foreground = AlbumTheme.GetBrush(null, AlbumTheme.Muted),
                        TextWrapping = TextWrapping.NoWrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(hintBlock, 1);
                    optionContent.Children.Add(hintBlock);
                }

                var item = new ListViewItem
                {
                    Content = optionContent,
                    Tag = option,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                listView.Items.Add(item);
                firstItem ??= item;
                topVisibleOption ??= option;

                bool matchesInitial = selectedUuid is { } uuid
                    ? option.Uuid == uuid
                    : allowAllGames
                        ? option.IsAllGames
                        : option.IsUnclassified && allowUnclassified;
                if (matchesInitial)
                {
                    itemToSelect = item;
                }
            }

            emptyText.Visibility = listView.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            listView.SelectedItem = itemToSelect ?? firstItem;
            suppressSelection = false;
            UpdatePrimaryState();
        }

        async void PopulateDebounced(string? rawQuery)
        {
            CancelSearchDebounce();
            if (string.IsNullOrWhiteSpace(rawQuery))
            {
                Populate(rawQuery);
                return;
            }

            var cts = new CancellationTokenSource();
            searchDebounceCts = cts;
            try
            {
                await Task.Delay(90, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (dialogClosed || cts.IsCancellationRequested || !ReferenceEquals(searchDebounceCts, cts))
            {
                return;
            }

            searchDebounceCts = null;
            cts.Dispose();
            Populate(rawQuery);
        }

        void HandleItemClick(ListViewItem item, PickerOption option)
        {
            suppressSelection = true;
            listView.SelectedItem = item;
            suppressSelection = false;
            UpdatePrimaryState();

            if (singleClickConfirm)
            {
                Confirm(option);
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (ReferenceEquals(lastClickedOption, option) &&
                now - lastClickAt <= TimeSpan.FromMilliseconds(450))
            {
                Confirm(option);
                return;
            }

            lastClickedOption = option;
            lastClickAt = now;
        }

        listView.SelectionChanged += (_, _) =>
        {
            if (!suppressSelection)
            {
                UpdatePrimaryState();
            }
        };
        listView.ItemClick += (_, args) =>
        {
            if (args.ClickedItem is ListViewItem { Tag: PickerOption option } item)
            {
                HandleItemClick(item, option);
            }
        };
        searchBox.TextChanged += (_, _) => PopulateDebounced(searchBox.Text);
        searchBox.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter)
            {
                return;
            }

            args.Handled = true;
            bool hadPendingSearch = searchDebounceCts is not null;
            CancelSearchDebounce();
            if (hadPendingSearch)
            {
                Populate(searchBox.Text);
            }

            Confirm(SelectedOption() ?? topVisibleOption);
        };
        dialog.Opened += (_, _) =>
        {
            searchBox.Focus(FocusState.Programmatic);
            searchBox.SelectAll();
        };
        dialog.Closed += (_, _) =>
        {
            dialogClosed = true;
            CancelSearchDebounce();
        };
        Populate(string.Empty);

        ContentDialogResult result = await showDialogAsync(dialog);
        PickerOption? selected = confirmedOption ??
            (result == ContentDialogResult.Primary ? SelectedOption() : null);
        if (selected is null)
        {
            return null;
        }

        return new GamePickResult(
            selected.Uuid,
            selected.Game,
            selected.Label,
            selected.IsUnclassified,
            selected.IsAllGames);
    }

    private static string? FormatRecentPlayHint(DateTimeOffset? lastPlayedAt)
    {
        if (lastPlayedAt is not { } playedAt)
        {
            return null;
        }

        DateTime localDate = playedAt.ToLocalTime().Date;
        DateTime today = DateTime.Today;
        string dateLabel = localDate == today
            ? "今天"
            : localDate == today.AddDays(-1)
                ? "昨天"
                : localDate.ToString("MM-dd", CultureInfo.InvariantCulture);
        return $"最近游玩 · {dateLabel}";
    }

    private sealed record PickerOption(
        Guid? Uuid,
        HostGameInfo? Game,
        string Label,
        string SearchBlob,
        bool IsUnclassified,
        bool IsAllGames,
        string? RecentHint);
}
