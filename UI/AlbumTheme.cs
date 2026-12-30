using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace PotatoVN.ScreenshotAlbum.UI;

internal enum AlbumBadgeTone
{
    Neutral,
    Accent,
    Green,
    Amber,
    Muted
}

internal static class AlbumTheme
{
    public const double ControlCornerRadius = 4;
    public const double CardCornerRadius = 6;

    public const string CardBackground = "CardBackgroundFillColorDefaultBrush";
    public const string Surface = "CardBackgroundFillColorSecondaryBrush";
    public const string Layer = "LayerFillColorDefaultBrush";
    public const string ControlFill = "ControlFillColorDefaultBrush";
    public const string Stroke = "CardStrokeColorDefaultBrush";
    public const string Primary = "TextFillColorPrimaryBrush";
    public const string Secondary = "TextFillColorSecondaryBrush";
    public const string Muted = "TextFillColorTertiaryBrush";
    public const string Accent = "AccentTextFillColorPrimaryBrush";
    public const string AccentFill = "AccentFillColorDefaultBrush";
    public const string TextOnAccent = "TextOnAccentFillColorPrimaryBrush";
    public const string ControlStrongStroke = "ControlStrongStrokeColorDefaultBrush";
    public const string Subtle = "SubtleFillColorSecondaryBrush";

    private static readonly IReadOnlyDictionary<string, Color> DarkFallbacks = new Dictionary<string, Color>(StringComparer.Ordinal)
    {
        [CardBackground] = Color.FromArgb(18, 255, 255, 255),
        [Surface] = Color.FromArgb(10, 255, 255, 255),
        [Layer] = Color.FromArgb(24, 255, 255, 255),
        [ControlFill] = Color.FromArgb(15, 255, 255, 255),
        [Stroke] = Color.FromArgb(24, 255, 255, 255),
        [Primary] = Color.FromArgb(255, 245, 245, 245),
        [Secondary] = Color.FromArgb(255, 190, 193, 198),
        [Muted] = Color.FromArgb(255, 150, 154, 160),
        [Accent] = Color.FromArgb(255, 120, 180, 255),
        [AccentFill] = Color.FromArgb(255, 91, 155, 255),
        [TextOnAccent] = Color.FromArgb(255, 0, 0, 0),
        [ControlStrongStroke] = Color.FromArgb(154, 255, 255, 255),
        [Subtle] = Color.FromArgb(16, 255, 255, 255)
    };

    private static readonly IReadOnlyDictionary<string, Color> LightFallbacks = new Dictionary<string, Color>(StringComparer.Ordinal)
    {
        [CardBackground] = Color.FromArgb(196, 255, 255, 255),
        [Surface] = Color.FromArgb(150, 246, 247, 250),
        [Layer] = Color.FromArgb(184, 255, 255, 255),
        [ControlFill] = Color.FromArgb(179, 255, 255, 255),
        [Stroke] = Color.FromArgb(26, 0, 0, 0),
        [Primary] = Color.FromArgb(255, 24, 25, 28),
        [Secondary] = Color.FromArgb(255, 88, 92, 100),
        [Muted] = Color.FromArgb(255, 118, 122, 132),
        [Accent] = Color.FromArgb(255, 0, 62, 146),
        [AccentFill] = Color.FromArgb(255, 0, 95, 184),
        [TextOnAccent] = Color.FromArgb(255, 255, 255, 255),
        [ControlStrongStroke] = Color.FromArgb(154, 0, 0, 0),
        [Subtle] = Color.FromArgb(16, 0, 0, 0)
    };

    public static ElementTheme CurrentTheme { get; private set; } = ElementTheme.Dark;

    private static bool IsLight(ElementTheme theme) => theme == ElementTheme.Light;

    public static void SetCurrentTheme(ElementTheme theme)
    {
        if (theme is ElementTheme.Dark or ElementTheme.Light)
        {
            CurrentTheme = theme;
        }
    }

    public static ElementTheme ResolveTheme(FrameworkElement? element, ElementTheme? fallback = null)
    {
        if (element?.ActualTheme is ElementTheme.Dark or ElementTheme.Light)
        {
            return element.ActualTheme;
        }

        if (fallback is ElementTheme.Dark or ElementTheme.Light)
        {
            return fallback.Value;
        }

        return CurrentTheme;
    }

    public static Color AccentColor() => GetBrush(CurrentTheme, AccentFill) is SolidColorBrush brush
        ? brush.Color
        : (IsLight(CurrentTheme) ? LightFallbacks : DarkFallbacks)[AccentFill];

    public static SolidColorBrush AccentBrushWithOpacity(double opacity)
    {
        Color color = AccentColor();
        color.A = (byte)Math.Round(255 * Math.Clamp(opacity, 0, 1));
        return new SolidColorBrush(color);
    }

    public static Brush GetBrush(FrameworkElement? element, string key)
    {
        ElementTheme theme = ResolveTheme(element);
        try
        {
            if (element is not null && TryFindBrush(element.Resources, theme, key, out Brush local))
            {
                return local;
            }
        }
        catch
        {
        }

        return GetBrush(theme, key);
    }

    public static Brush GetBrush(ElementTheme theme, string key)
    {
        theme = IsLight(theme) ? ElementTheme.Light : ElementTheme.Dark;
        try
        {
            if (Application.Current?.Resources is { } resources &&
                TryFindBrush(resources, theme, key, out Brush application))
            {
                return application;
            }
        }
        catch
        {
        }

        IReadOnlyDictionary<string, Color> palette = IsLight(theme) ? LightFallbacks : DarkFallbacks;
        Color color = palette.TryGetValue(key, out Color fallback)
            ? fallback
            : (IsLight(theme) ? LightFallbacks : DarkFallbacks)[Primary];
        return new SolidColorBrush(color);
    }

    public static TextBlock Text(string value, double size = 14, string brushKey = Primary, Windows.UI.Text.FontWeight? weight = null) => new()
    {
        Text = value,
        FontSize = size,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = GetBrush(null, brushKey),
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    public static TextBlock Line(string value, double size = 12, string brushKey = Secondary, bool bold = false)
    {
        TextBlock line = Text(value, size, brushKey, bold ? FontWeights.SemiBold : FontWeights.Normal);
        line.TextWrapping = TextWrapping.NoWrap;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        return line;
    }

    public static StackPanel Stack(double spacing, params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (UIElement child in children)
        {
            panel.Children.Add(child);
        }

        return panel;
    }

    public static StackPanel Row(double spacing, params UIElement[] children)
    {
        StackPanel panel = Stack(spacing, children);
        panel.Orientation = Orientation.Horizontal;
        panel.VerticalAlignment = VerticalAlignment.Center;
        return panel;
    }

    public static Grid Pair(FrameworkElement left, FrameworkElement right, double leftWeight = 1, double rightWeight = 0, double spacing = 8)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftWeight, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = rightWeight == 0 ? GridLength.Auto : new GridLength(rightWeight, GridUnitType.Star)
        });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    public static Border Card(UIElement content, bool inner = false, double radius = CardCornerRadius, Thickness? padding = null) => new()
    {
        Background = GetBrush(null, inner ? Surface : CardBackground),
        BorderBrush = GetBrush(null, Stroke),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius),
        Padding = padding ?? new Thickness(inner ? 12 : 16),
        Child = content
    };

    public static Border Pill(string label, bool accent = false) => new()
    {
        Background = accent ? AccentBrushWithOpacity(0.12) : GetBrush(null, Subtle),
        CornerRadius = new CornerRadius(ControlCornerRadius),
        Padding = new Thickness(9, 3, 9, 3),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
        Child = Line(label, 11.5, accent ? Accent : Secondary, accent)
    };

    public static Border Badge(string label, AlbumBadgeTone tone)
    {
        _ = tone;
        return new Border
        {
            Background = GetBrush(null, Surface),
            BorderBrush = GetBrush(null, Stroke),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(ControlCornerRadius),
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush(null, Secondary),
                TextWrapping = TextWrapping.NoWrap
            }
        };
    }

    private static readonly FontFamily UiMixedFontFamily = new("Microsoft YaHei UI, Segoe UI Variable Text, Segoe UI");

    public static StackPanel ButtonContent(string label, string? glyph = null)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = string.IsNullOrEmpty(glyph) ? 0 : 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrEmpty(glyph))
        {
            content.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Margin = new Thickness(0, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontFamily = UiMixedFontFamily,
            VerticalAlignment = VerticalAlignment.Center
        });
        return content;
    }

    public static Button ActionButton(string label, string? glyph = null, bool accent = false, bool subtle = true)
    {
        var button = new Button
        {
            Content = ButtonContent(label, glyph),
            MinHeight = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(ControlCornerRadius)
        };

        if (accent)
        {
            if (TryGetStyle("AccentButtonStyle", out Style? accentStyle))
            {
                button.Style = accentStyle;
            }
            else
            {
                button.Background = GetBrush(null, AccentFill);
                button.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                button.BorderThickness = new Thickness(0);
                SetResourceBrush(button, "ButtonBackgroundPointerOver", AccentBrushWithOpacity(0.88));
                SetResourceBrush(button, "ButtonBackgroundPressed", AccentBrushWithOpacity(0.78));
            }
        }
        else if (subtle)
        {
            StyleSubtleButton(button);
        }
        else
        {
            button.BorderThickness = new Thickness(1);
        }

        return button;
    }

    public static Button IconButton(string glyph, string? tooltip = null, double size = 32)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Width = size,
            Height = size,
            Padding = new Thickness(0),
            MinWidth = size,
            MinHeight = size,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        StyleSubtleButton(button);
        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            ToolTipService.SetToolTip(button, tooltip);
        }

        return button;
    }

    public static void SetResourceBrush(FrameworkElement element, string key, Brush brush)
    {
        if (brush is SolidColorBrush solid)
        {
            element.Resources[key] = new SolidColorBrush(solid.Color)
            {
                Opacity = solid.Opacity
            };
            return;
        }

        element.Resources[key] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private static readonly SolidColorBrush SharedTransparentBrush = new(Microsoft.UI.Colors.Transparent);

    public static Button StyleSubtleButton(Button button, double cornerRadius = ControlCornerRadius)
    {
        SolidColorBrush transparent = SharedTransparentBrush;
        button.Background = transparent;
        button.BorderBrush = transparent;
        button.BorderThickness = new Thickness(0);
        button.CornerRadius = new CornerRadius(cornerRadius);
        button.Foreground = GetBrush(null, Primary);
        SetResourceBrush(button, "ButtonBackground", transparent);
        SetResourceBrush(button, "ButtonBackgroundDisabled", transparent);
        SetResourceBrush(button, "ButtonBorderBrush", transparent);
        SetResourceBrush(button, "ButtonBorderBrushPointerOver", transparent);
        SetResourceBrush(button, "ButtonBorderBrushPressed", transparent);
        SetResourceBrush(button, "ButtonBorderBrushDisabled", transparent);
        return button;
    }

    public static Button BareButton(Button button, double cornerRadius = CardCornerRadius)
    {
        SolidColorBrush transparent = SharedTransparentBrush;
        button.Background = transparent;
        button.BorderBrush = transparent;
        button.BorderThickness = new Thickness(0);
        button.Padding = new Thickness(0);
        button.MinWidth = 0;
        button.MinHeight = 0;
        button.CornerRadius = new CornerRadius(cornerRadius);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        SetResourceBrush(button, "ButtonBackground", transparent);
        SetResourceBrush(button, "ButtonBackgroundPointerOver", transparent);
        SetResourceBrush(button, "ButtonBackgroundPressed", transparent);
        SetResourceBrush(button, "ButtonBackgroundDisabled", transparent);
        SetResourceBrush(button, "ButtonBorderBrush", transparent);
        SetResourceBrush(button, "ButtonBorderBrushPointerOver", transparent);
        SetResourceBrush(button, "ButtonBorderBrushPressed", transparent);
        SetResourceBrush(button, "ButtonBorderBrushDisabled", transparent);
        return button;
    }

    private sealed class SelectionPillState
    {
        public required Border Chrome { get; init; }
        public required TextBlock Label { get; init; }
        public bool Selected { get; set; }
        public bool IsPointerOver { get; set; }
        public bool IsPressed { get; set; }
    }

    public static Button SelectionPillButton(string label)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.Normal,
            FontFamily = UiMixedFontFamily,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var chrome = new Border
        {
            Child = text,
            Padding = new Thickness(10, 0, 10, 0),
            MinHeight = 26,
            CornerRadius = new CornerRadius(ControlCornerRadius),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };

        var button = new Button
        {
            Content = chrome,
            VerticalAlignment = VerticalAlignment.Center
        };
        BareButton(button, ControlCornerRadius);

        var state = new SelectionPillState
        {
            Chrome = chrome,
            Label = text
        };
        button.Tag = state;
        button.PointerEntered += (_, _) =>
        {
            state.IsPointerOver = true;
            UpdateSelectionPillVisual(button, state);
        };
        button.PointerExited += (_, _) =>
        {
            state.IsPointerOver = false;
            state.IsPressed = false;
            UpdateSelectionPillVisual(button, state);
        };
        button.PointerCanceled += (_, _) =>
        {
            state.IsPointerOver = false;
            state.IsPressed = false;
            UpdateSelectionPillVisual(button, state);
        };
        button.PointerCaptureLost += (_, _) =>
        {
            state.IsPressed = false;
            UpdateSelectionPillVisual(button, state);
        };
        button.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) =>
            {
                state.IsPressed = true;
                UpdateSelectionPillVisual(button, state);
            }),
            handledEventsToo: true);
        button.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) =>
            {
                state.IsPressed = false;
                UpdateSelectionPillVisual(button, state);
            }),
            handledEventsToo: true);
        button.IsEnabledChanged += (_, _) => UpdateSelectionPillVisual(button, state);

        ApplySelectionPillStyle(button, false);
        return button;
    }

    public static void ApplySelectionPillStyle(Button button, bool selected)
    {
        if (button.Tag is SelectionPillState state)
        {
            state.Selected = selected;
            UpdateSelectionPillVisual(button, state);
            return;
        }

        Brush background = selected ? GetBrush(null, ControlFill) : GetBrush(null, Subtle);
        Brush foreground = GetBrush(null, selected ? Primary : Secondary);
        Brush border = GetBrush(null, selected ? AccentFill : Stroke);
        button.Background = background;
        button.Foreground = foreground;
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);
        if (button.Content is TextBlock textBlock)
        {
            textBlock.Foreground = foreground;
            textBlock.FontWeight = FontWeights.Normal;
        }
    }

    private static void UpdateSelectionPillVisual(Button button, SelectionPillState state)
    {
        bool enabled = button.IsEnabled;
        Brush background = !enabled
            ? GetBrush(null, state.Selected ? ControlFill : Subtle)
            : state.IsPressed
                ? GetBrush(null, Layer)
                : state.IsPointerOver
                    ? GetBrush(null, state.Selected ? CardBackground : ControlFill)
                    : GetBrush(null, state.Selected ? ControlFill : Subtle);
        Brush foreground = !enabled
            ? GetBrush(null, Muted)
            : state.Selected || state.IsPointerOver || state.IsPressed
                ? GetBrush(null, Primary)
                : GetBrush(null, Secondary);
        Brush border = GetBrush(null, state.Selected ? AccentFill : Stroke);

        state.Chrome.Background = background;
        state.Chrome.BorderBrush = border;
        state.Label.Foreground = foreground;
        state.Label.FontWeight = FontWeights.Normal;
    }

    public static Style? ResolveContentDialogStyle() =>
        TryGetStyle("DefaultContentDialogStyle", out Style? style) ? style : null;

    public static Style? ResolveFlyoutPresenterStyle() =>
        TryGetStyle("DefaultFlyoutPresenterStyle", out Style? style) ? style : null;

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0)
        {
            return "—";
        }

        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double kilobytes = bytes / 1024d;
        if (kilobytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kilobytes:0.0} KB");
        }

        double megabytes = kilobytes / 1024d;
        if (megabytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{megabytes:0.0} MB");
        }

        double gigabytes = megabytes / 1024d;
        return string.Create(CultureInfo.InvariantCulture, $"{gigabytes:0.00} GB");
    }

    public static string FormatAttributionLabel(string? source) => source switch
    {
        Models.AttributionSources.LiveSession => "实时会话",
        Models.AttributionSources.ProcessMatch => "进程匹配",
        Models.AttributionSources.PlaySessionsHistory => "时段匹配",
        Models.AttributionSources.DailyPlayTimeHistory => "当日时长",
        Models.AttributionSources.FileNameMatch => "文件名匹配",
        Models.AttributionSources.Manual => "手动归属",
        _ => "未归类"
    };

    public static string FormatRelativeDateHeader(DateTimeOffset capturedAt)
    {
        DateTime local = capturedAt.LocalDateTime;
        string weekday = local.DayOfWeek switch
        {
            DayOfWeek.Monday => "一",
            DayOfWeek.Tuesday => "二",
            DayOfWeek.Wednesday => "三",
            DayOfWeek.Thursday => "四",
            DayOfWeek.Friday => "五",
            DayOfWeek.Saturday => "六",
            _ => "日"
        };
        return $"{local:yyyy年M月d日}  周{weekday}";
    }

    public static string FormatRelativeTime(DateTimeOffset capturedAt)
    {
        DateTimeOffset localNow = DateTimeOffset.Now.ToLocalTime();
        DateTimeOffset localCaptured = capturedAt.ToLocalTime();
        TimeSpan elapsed = localNow - localCaptured;

        if (elapsed < TimeSpan.Zero)
        {
            if (elapsed > TimeSpan.FromMinutes(-5))
            {
                return "刚刚";
            }

            return localCaptured.Year == localNow.Year
                ? localCaptured.ToString("MM-dd", CultureInfo.InvariantCulture)
                : localCaptured.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (elapsed.TotalMinutes < 1)
        {
            return "刚刚";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{(int)elapsed.TotalMinutes} 分钟前";
        }

        if (localCaptured.Date == localNow.Date && elapsed.TotalHours < 24)
        {
            return $"{(int)elapsed.TotalHours} 小时前";
        }

        if (localCaptured.Date == localNow.Date.AddDays(-1))
        {
            return $"昨天 {localCaptured:HH:mm}";
        }

        int calendarDays = (localNow.Date - localCaptured.Date).Days;
        if (calendarDays >= 2 && calendarDays < 7)
        {
            return $"{calendarDays} 天前";
        }

        if (localCaptured.Year == localNow.Year)
        {
            return localCaptured.ToString("MM-dd", CultureInfo.InvariantCulture);
        }

        return localCaptured.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool TryGetStyle(string key, out Style? style)
    {
        style = null;
        try
        {
            if (Application.Current?.Resources is { } resources &&
                resources.TryGetValue(key, out object? raw) &&
                raw is Style resourceStyle)
            {
                style = resourceStyle;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool TryFindBrush(ResourceDictionary resources, ElementTheme theme, string key, out Brush brush)
    {
        bool appMatchesTheme = Application.Current is not null &&
            (theme == ElementTheme.Light) == (Application.Current.RequestedTheme == ApplicationTheme.Light);
        if (!appMatchesTheme)
        {
            brush = null!;
            return false;
        }

        string themeName = theme == ElementTheme.Light ? "Light" : "Dark";
        return TryThemedBrush(resources, themeName, key, out brush) ||
               TryThemedBrush(resources, "Default", key, out brush) ||
               TryDictionaryValue(resources, key, out brush);
    }

    private static bool TryThemedBrush(ResourceDictionary resources, string themeName, string key, out Brush brush)
    {
        if (TryGetThemeDictionary(resources.ThemeDictionaries, themeName, out ResourceDictionary? themeDictionary) &&
            themeDictionary is not null &&
            TryDictionaryValue(themeDictionary, key, out brush))
        {
            return true;
        }

        var merged = resources.MergedDictionaries;
        for (int index = merged.Count - 1; index >= 0; index--)
        {
            if (TryThemedBrush(merged[index], themeName, key, out brush))
            {
                return true;
            }
        }

        brush = null!;
        return false;
    }

    private static bool TryDictionaryValue(ResourceDictionary resources, string key, out Brush brush)
    {
        if (resources.ContainsKey(key) && resources[key] is Brush resourceBrush)
        {
            brush = resourceBrush;
            return true;
        }

        foreach (ResourceDictionary merged in resources.MergedDictionaries)
        {
            if (TryDictionaryValue(merged, key, out brush))
            {
                return true;
            }
        }

        brush = null!;
        return false;
    }

    private static bool TryGetThemeDictionary(IDictionary<object, object> dictionaries, string key, out ResourceDictionary? dictionary)
    {
        if (dictionaries.TryGetValue(key, out object? value) && value is ResourceDictionary resourceDictionary)
        {
            dictionary = resourceDictionary;
            return true;
        }

        dictionary = null;
        return false;
    }
}

internal sealed class ResponsiveGridPanel : Panel
{
    public int MinColumns { get; set; } = 1;

    public int MaxColumns { get; set; } = 5;

    public double MinItemWidth { get; set; } = 220;

    public double ColumnSpacing { get; set; } = 12;

    public double RowSpacing { get; set; } = 12;

    public double ItemAspectRatio { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Children.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        bool hasFiniteWidth = !double.IsInfinity(availableSize.Width) &&
                              !double.IsNaN(availableSize.Width) &&
                              availableSize.Width > 0;
        int columns = CalculateColumns(hasFiniteWidth ? availableSize.Width : double.NaN, count);
        double itemWidth = hasFiniteWidth
            ? Math.Max(1, (availableSize.Width - (ColumnSpacing * (columns - 1))) / columns)
            : Math.Max(1, MinItemWidth);
        double fixedHeight = ItemAspectRatio > 0 ? itemWidth / ItemAspectRatio : 0;
        int rows = (int)Math.Ceiling(count / (double)columns);
        double[] rowHeights = new double[rows];

        for (int index = 0; index < count; index++)
        {
            UIElement child = Children[index];
            child.Measure(new Size(itemWidth, fixedHeight > 0 ? fixedHeight : double.PositiveInfinity));
            if (fixedHeight <= 0)
            {
                int row = index / columns;
                rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
            }
        }

        double totalHeight = 0;
        for (int row = 0; row < rows; row++)
        {
            totalHeight += fixedHeight > 0 ? fixedHeight : rowHeights[row];
            if (row < rows - 1)
            {
                totalHeight += RowSpacing;
            }
        }

        double totalWidth = hasFiniteWidth
            ? availableSize.Width
            : (itemWidth * columns) + (ColumnSpacing * Math.Max(0, columns - 1));
        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        if (count == 0)
        {
            return finalSize;
        }

        double width = finalSize.Width > 0 ? finalSize.Width : MinItemWidth;
        int columns = CalculateColumns(width, count);
        double itemWidth = Math.Max(1, (width - (ColumnSpacing * (columns - 1))) / columns);
        double fixedHeight = ItemAspectRatio > 0 ? itemWidth / ItemAspectRatio : 0;
        double y = 0;

        for (int index = 0; index < count; index += columns)
        {
            int rowCount = Math.Min(columns, count - index);
            double rowHeight = fixedHeight;
            if (rowHeight <= 0)
            {
                for (int column = 0; column < rowCount; column++)
                {
                    rowHeight = Math.Max(rowHeight, Children[index + column].DesiredSize.Height);
                }
            }

            for (int column = 0; column < rowCount; column++)
            {
                double x = column * (itemWidth + ColumnSpacing);
                Children[index + column].Arrange(new Rect(x, y, itemWidth, rowHeight));
            }

            y += rowHeight + RowSpacing;
        }

        return finalSize;
    }

    private int CalculateColumns(double width, int count)
    {
        int min = Math.Clamp(MinColumns, 1, Math.Max(1, MaxColumns));
        int max = Math.Max(min, MaxColumns);
        if (double.IsNaN(width))
        {
            return Math.Min(max, Math.Max(min, count));
        }

        double estimated = Math.Floor((width + ColumnSpacing) / (Math.Max(1, MinItemWidth) + ColumnSpacing));
        return (int)Math.Clamp(estimated, min, max);
    }
}

internal sealed class AspectRatioPanel : Panel
{
    public double AspectRatio { get; set; } = 16d / 9d;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = !double.IsInfinity(availableSize.Width) && availableSize.Width > 0
            ? availableSize.Width
            : 320;
        double height = width / Math.Max(0.01, AspectRatio);
        foreach (UIElement child in Children)
        {
            child.Measure(new Size(width, height));
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = double.IsFinite(finalSize.Width) ? Math.Max(0, finalSize.Width) : 0;
        double height = double.IsFinite(finalSize.Height) ? Math.Max(0, finalSize.Height) : 0;
        foreach (UIElement child in Children)
        {
            child.Arrange(new Rect(0, 0, width, height));
        }

        return new Size(width, height);
    }
}

internal sealed class FlowPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 8;

    public double VerticalSpacing { get; set; } = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        double wrapWidth = !double.IsInfinity(availableSize.Width) &&
                           !double.IsNaN(availableSize.Width) &&
                           availableSize.Width > 0
            ? availableSize.Width
            : double.PositiveInfinity;
        double x = 0;
        double y = 0;
        double rowHeight = 0;
        double maxRowWidth = 0;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(new Size(wrapWidth, double.PositiveInfinity));
            Size desired = child.DesiredSize;
            if (!double.IsPositiveInfinity(wrapWidth) && x > 0 && x + desired.Width > wrapWidth)
            {
                maxRowWidth = Math.Max(maxRowWidth, x - HorizontalSpacing);
                x = 0;
                y += rowHeight + VerticalSpacing;
                rowHeight = 0;
            }

            x += desired.Width + HorizontalSpacing;
            rowHeight = Math.Max(rowHeight, desired.Height);
            maxRowWidth = Math.Max(maxRowWidth, x - HorizontalSpacing);
        }

        return new Size(maxRowWidth, y + rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double wrapWidth = finalSize.Width > 0 ? finalSize.Width : double.PositiveInfinity;
        double x = 0;
        double y = 0;
        double rowHeight = 0;
        var row = new List<(UIElement Child, double X, Size Desired)>();

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            Size desired = child.DesiredSize;
            if (desired.Width <= 0 && desired.Height <= 0)
            {
                child.Measure(new Size(wrapWidth, double.PositiveInfinity));
                desired = child.DesiredSize;
            }

            if (!double.IsPositiveInfinity(wrapWidth) && x > 0 && x + desired.Width > wrapWidth)
            {
                ArrangeRow();
            }

            row.Add((child, x, desired));
            x += desired.Width + HorizontalSpacing;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        ArrangeRow();
        return finalSize;

        void ArrangeRow()
        {
            if (row.Count == 0)
            {
                return;
            }

            foreach ((UIElement child, double childX, Size desired) in row)
            {
                double childY = y + Math.Max(0, (rowHeight - desired.Height) / 2);
                child.Arrange(new Rect(childX, childY, desired.Width, desired.Height));
            }

            row.Clear();
            x = 0;
            y += rowHeight + VerticalSpacing;
            rowHeight = 0;
        }
    }
}
