using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using GalgameManager.Models;
using GalgameManager.WinApp.Base.Contracts;
using PotatoVN.ScreenshotAlbum.Models;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Safely extracts a host-decoupled <see cref="HostGameInfo"/> snapshot list from
/// <see cref="IPotatoVnApi.GetAllGames"/> and provides Windows-safe folder-name sanitation.
/// </summary>
internal sealed class HostGameCatalog
{
    private const int MaxFolderNameLength = 80;
    private const string FallbackUnclassified = "_未归类";
    private const string UnnamedGameDisplayName = "未命名作品";

    private static readonly string[] DateFormats =
    {
        "yyyy/M/d",
        "yyyy/MM/dd",
        "yyyy-M-d",
        "yyyy-MM-dd",
        "yyyy.M.d",
        "yyyy.MM.dd"
    };

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> ReservedNames = BuildReservedNames();

    public List<HostGameInfo> Extract(IPotatoVnApi hostApi)
    {
        var result = new List<HostGameInfo>();
        if (hostApi is null)
        {
            return result;
        }

        List<Galgame>? games;
        try
        {
            games = hostApi.GetAllGames();
        }
        catch
        {
            return result;
        }

        if (games is null)
        {
            return result;
        }

        foreach (Galgame game in games)
        {
            if (game is null)
            {
                continue;
            }

            try
            {
                result.Add(Map(game));
            }
            catch
            {
                // Skip a single malformed host entry rather than failing the whole snapshot.
            }
        }

        return result;
    }

    public static string SanitizeFolderName(string? rawName, Guid? gameUuid)
    {
        string fallback = BuildFallback(gameUuid);
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var builder = new StringBuilder(rawName.Length);
        foreach (char c in rawName)
        {
            builder.Append(Array.IndexOf(InvalidFileNameChars, c) >= 0 ? '_' : c);
        }

        string sanitized = Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        sanitized = sanitized.TrimEnd('.', ' ');

        if (sanitized.Length > MaxFolderNameLength)
        {
            sanitized = sanitized.Substring(0, MaxFolderNameLength).TrimEnd('.', ' ');
        }

        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return fallback;
        }

        if (IsReservedName(sanitized))
        {
            sanitized = "_" + sanitized;
            if (sanitized.Length > MaxFolderNameLength)
            {
                sanitized = sanitized.Substring(0, MaxFolderNameLength).TrimEnd('.', ' ');
            }
        }

        return sanitized;
    }

    public static bool TryParsePlayDate(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (DateTime.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime exact))
        {
            date = DateOnly.FromDateTime(exact);
            return true;
        }

        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime parsed))
        {
            date = DateOnly.FromDateTime(parsed);
            return true;
        }

        return false;
    }

    private static HostGameInfo Map(Galgame game)
    {
        string name = CleanText(game.Name?.Value);
        string chineseName = CleanText(game.ChineseName?.Value);
        if (string.IsNullOrEmpty(chineseName))
        {
            chineseName = CleanText(game.CnName);
        }
        string originalName = CleanText(game.OriginalName?.Value);

        string displayName = !string.IsNullOrEmpty(name)
            ? name
            : !string.IsNullOrEmpty(chineseName)
                ? chineseName
                : !string.IsNullOrEmpty(originalName)
                    ? originalName
                    : UnnamedGameDisplayName;

        Dictionary<DateOnly, int> dailyPlayedMinutes = ParsePlayedTime(game.PlayedTime);

        return new HostGameInfo
        {
            Uuid = game.Uuid,
            DisplayName = displayName,
            ChineseName = chineseName,
            OriginalName = originalName,
            CoverImagePath = CleanImagePath(game.ImagePath?.Value),
            HeaderImagePath = CleanImagePath(game.HeaderImagePath?.Value),
            LocalPath = SafeRead(() => game.LocalPath),
            ExePath = TryReadStringProperty(game, "ExePath"),
            ProcessName = TryReadStringProperty(game, "ProcessName"),
            LastPlayedAt = ResolveLastPlayedAt(game, dailyPlayedMinutes),
            DailyPlayedMinutes = dailyPlayedMinutes
        };
    }

    private static DateTimeOffset? ResolveLastPlayedAt(
        Galgame game,
        IReadOnlyDictionary<DateOnly, int> dailyPlayedMinutes)
    {
        DateTimeOffset? hostLastPlayedAt = TryReadLastPlayedAt(game);
        if (hostLastPlayedAt is not null)
        {
            return hostLastPlayedAt;
        }

        if (dailyPlayedMinutes.Count == 0)
        {
            return null;
        }

        DateOnly latestDate = dailyPlayedMinutes.Keys.Max();
        DateTime localMidnight = DateTime.SpecifyKind(
            latestDate.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Local);
        return new DateTimeOffset(localMidnight);
    }

    private static readonly string[] LastPlayPropertyNames =
    {
        "LastPlayTime",
        "LastPlayed",
        "LastPlay",
        "LastSuccessfulLaunchTime"
    };

    private static DateTimeOffset? TryReadLastPlayedAt(object target)
    {
        DateTimeOffset? best = null;
        Type type = target.GetType();
        foreach (string propertyName in LastPlayPropertyNames)
        {
            try
            {
                PropertyInfo? property = type.GetProperty(
                    propertyName,
                    BindingFlags.Public | BindingFlags.Instance);
                if (property is null || !property.CanRead)
                {
                    continue;
                }

                object? raw = property.GetValue(target);
                if (raw is not null && raw is not DateTime && raw is not DateTimeOffset)
                {
                    PropertyInfo? valueProp = raw.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
                    if (valueProp is not null && valueProp.CanRead)
                    {
                        raw = valueProp.GetValue(raw);
                    }
                }

                DateTimeOffset? parsed = raw switch
                {
                    DateTime dateTime when dateTime.Year >= 2000 => ToDateTimeOffset(dateTime),
                    DateTimeOffset dateTimeOffset when dateTimeOffset.Year >= 2000 => dateTimeOffset,
                    _ => null
                };
                if (parsed is not null && (best is null || parsed.Value > best.Value))
                {
                    best = parsed;
                }
            }
            catch
            {
                // Ignore inaccessible host properties across versions.
            }
        }

        return best;
    }

    private static DateTimeOffset ToDateTimeOffset(DateTime value)
    {
        if (value.Kind == DateTimeKind.Utc)
        {
            return new DateTimeOffset(value);
        }

        DateTime local = value.Kind == DateTimeKind.Local
            ? value
            : DateTime.SpecifyKind(value, DateTimeKind.Local);
        return new DateTimeOffset(local);
    }

    /// <summary>
    /// Reads a string property by name. Used for Galgame.ExePath / ProcessName which PotatoVN marks
    /// obsolete in favor of per-installation config but still populates; reflection keeps us robust
    /// across PVN versions and avoids obsolete-member warnings.
    /// </summary>
    private static string? TryReadStringProperty(object target, string propertyName)
    {
        try
        {
            PropertyInfo? property = target.GetType().GetProperty(
                propertyName,
                BindingFlags.Public | BindingFlags.Instance);
            if (property is null || property.PropertyType != typeof(string))
            {
                return null;
            }

            string? value = property.GetValue(target) as string;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<DateOnly, int> ParsePlayedTime(Dictionary<string, int>? playedTime)
    {
        var daily = new Dictionary<DateOnly, int>();
        if (playedTime is null)
        {
            return daily;
        }

        foreach (KeyValuePair<string, int> pair in playedTime)
        {
            if (pair.Value <= 0 || string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }

            if (TryParsePlayDate(pair.Key, out DateOnly date))
            {
                daily[date] = daily.GetValueOrDefault(date) + pair.Value;
            }
        }

        return daily;
    }

    private static string CleanText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value.Trim();
        if (string.Equals(trimmed, Galgame.DefaultString, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static string? CleanImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string trimmed = path.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        if (trimmed.StartsWith("ms-appx:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(trimmed, Galgame.DefaultImagePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? fileUri) &&
                fileUri.IsFile)
            {
                return fileUri.LocalPath;
            }
        }
        catch
        {
            // Ignore malformed URI and keep the raw value.
        }

        return trimmed;
    }

    private static string? SafeRead(Func<string?> accessor)
    {
        try
        {
            string? value = accessor();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string BuildFallback(Guid? gameUuid)
    {
        if (gameUuid is { } uuid && uuid != Guid.Empty)
        {
            return "Game_" + uuid.ToString("N").Substring(0, 8);
        }

        return FallbackUnclassified;
    }

    private static bool IsReservedName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = dot >= 0 ? name.Substring(0, dot) : name;
        return ReservedNames.Contains(stem.Trim());
    }

    private static HashSet<string> BuildReservedNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL"
        };

        for (int i = 1; i <= 9; i++)
        {
            set.Add("COM" + i.ToString(CultureInfo.InvariantCulture));
            set.Add("LPT" + i.ToString(CultureInfo.InvariantCulture));
        }

        return set;
    }
}
