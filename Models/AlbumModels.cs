using System.Text.Json.Serialization;

namespace PotatoVN.ScreenshotAlbum.Models;

/// <summary>
/// Attribution source constants recorded on every <see cref="ScreenshotRecord"/>.
/// </summary>
internal static class AttributionSources
{
    public const string LiveSession = "live_session";
    public const string ProcessMatch = "process_match";
    public const string PlaySessionsHistory = "play_sessions_history";
    public const string DailyPlayTimeHistory = "daily_play_time_history";
    public const string FileNameMatch = "filename_match";
    public const string Manual = "manual";
    public const string Unclassified = "unclassified";
}

internal static class CapturePresets
{
    public const string MagpieOnly = "MagpieOnly";
    public const string MagpieAndWindowsInGame = "MagpieAndWindowsInGame";
    public const string Custom = "Custom";
}

/// <summary>
/// Persisted user-facing tunables for the screenshot album. JSON-serializable, versioned.
/// </summary>
internal sealed class AlbumSettings
{
    public const int CurrentVersion = 1;
    public const string DefaultFileNamePatterns = "Magpie_*.png;Magpie_*.jpg;Magpie_*.webp";
    public const string WindowsNativeFileNamePatterns = "*.png;*.jpg;*.jpeg;*.webp;*.bmp";
    public const string ArchiveModeMove = "Move";
    public const string ArchiveModeCopy = "Copy";
    public const string DefaultUnclassifiedFolderName = "_未归类";

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("archiveRoot")]
    public string ArchiveRoot { get; set; }

    /// <summary>Empty/null means auto-resolve from Magpie config (or MyPictures\Screenshots).</summary>
    [JsonPropertyName("watchDirectory")]
    public string? WatchDirectory { get; set; }

    [JsonPropertyName("fileNamePatterns")]
    public string FileNamePatterns { get; set; } = DefaultFileNamePatterns;

    [JsonPropertyName("capturePreset")]
    public string CapturePreset { get; set; } = CapturePresets.MagpieOnly;

    /// <summary>Either <see cref="ArchiveModeMove"/> or <see cref="ArchiveModeCopy"/>.</summary>
    [JsonPropertyName("archiveMode")]
    public string ArchiveMode { get; set; } = ArchiveModeMove;

    [JsonPropertyName("autoArchiveEnabled")]
    public bool AutoArchiveEnabled { get; set; } = true;

    [JsonPropertyName("postExitGraceSeconds")]
    public int PostExitGraceSeconds { get; set; } = 20;

    [JsonPropertyName("unclassifiedFolderName")]
    public string UnclassifiedFolderName { get; set; } = DefaultUnclassifiedFolderName;

    [JsonPropertyName("playSessionsFilePath")]
    public string PlaySessionsFilePath { get; set; }

    [JsonPropertyName("ignoredHistorySha256Prefixes")]
    public List<string> IgnoredHistorySha256Prefixes { get; set; } = new();

    [JsonPropertyName("historyIncludeOtherScreenshots")]
    public bool HistoryIncludeOtherScreenshots { get; set; }

    [JsonPropertyName("historyPlayDaysOnly")]
    public bool HistoryPlayDaysOnly { get; set; } = true;

    public AlbumSettings()
    {
        ArchiveRoot = ComputeDefaultArchiveRoot();
        PlaySessionsFilePath = ComputeDefaultPlaySessionsFilePath();
    }

    [JsonIgnore]
    public bool IsMoveMode => string.Equals(NormalizedArchiveMode, ArchiveModeMove, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string NormalizedArchiveMode =>
        string.Equals(ArchiveMode, ArchiveModeCopy, StringComparison.OrdinalIgnoreCase) ? ArchiveModeCopy : ArchiveModeMove;

    public static string ComputeDefaultArchiveRoot()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
        {
            pictures = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(pictures, "PotatoVN", "Screenshots");
    }

    public static string ComputeDefaultPlaySessionsFilePath()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, ".potatovn-playsessions", "sessions.jsonl");
    }
}

/// <summary>
/// A single archived screenshot entry stored in the album index.
/// </summary>
internal sealed class ScreenshotRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Null/empty when the screenshot could not be attributed to a game.</summary>
    [JsonPropertyName("gameUuid")]
    public string? GameUuid { get; set; }

    [JsonPropertyName("gameNameSnapshot")]
    public string GameNameSnapshot { get; set; } = string.Empty;

    /// <summary>Path relative to <see cref="AlbumSettings.ArchiveRoot"/> (e.g. 游戏名\20261226_135417.png).</summary>
    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("originalFileName")]
    public string OriginalFileName { get; set; } = string.Empty;

    [JsonPropertyName("originalSourceDirectory")]
    public string? OriginalSourceDirectory { get; set; }

    [JsonPropertyName("capturedAt")]
    public DateTimeOffset CapturedAt { get; set; }

    [JsonPropertyName("archivedAt")]
    public DateTimeOffset ArchivedAt { get; set; }

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }

    /// <summary>First 16 lowercase hex chars of the SHA-256 of the file contents.</summary>
    [JsonPropertyName("sha256Prefix")]
    public string Sha256Prefix { get; set; } = string.Empty;

    [JsonPropertyName("attributionSource")]
    public string AttributionSource { get; set; } = AttributionSources.Unclassified;

    [JsonPropertyName("isFavorite")]
    public bool IsFavorite { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    public ScreenshotRecord Clone() => new()
    {
        Id = Id,
        GameUuid = GameUuid,
        GameNameSnapshot = GameNameSnapshot,
        RelativePath = RelativePath,
        OriginalFileName = OriginalFileName,
        OriginalSourceDirectory = OriginalSourceDirectory,
        CapturedAt = CapturedAt,
        ArchivedAt = ArchivedAt,
        FileSize = FileSize,
        Sha256Prefix = Sha256Prefix,
        AttributionSource = AttributionSource,
        IsFavorite = IsFavorite,
        Note = Note
    };
}

/// <summary>
/// Root document persisted to <c>index.json</c>.
/// </summary>
internal sealed class AlbumIndexDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("entries")]
    public List<ScreenshotRecord> Entries { get; set; } = new();
}

/// <summary>
/// Lightweight, host-decoupled snapshot of a single PotatoVN <c>Galgame</c> entry used for
/// attribution and process matching. Never persisted.
/// </summary>
internal sealed class HostGameInfo
{
    public Guid Uuid { get; init; }

    public string DisplayName { get; init; } = string.Empty;

    public string ChineseName { get; init; } = string.Empty;

    public string OriginalName { get; init; } = string.Empty;

    public string? CoverImagePath { get; init; }

    public string? HeaderImagePath { get; init; }

    public string? LocalPath { get; init; }

    public string? ExePath { get; init; }

    public string? ProcessName { get; init; }

    public DateTimeOffset? LastPlayedAt { get; init; }

    public Dictionary<DateOnly, int> DailyPlayedMinutes { get; init; } = new();
}
