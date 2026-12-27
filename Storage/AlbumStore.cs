using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using PotatoVN.ScreenshotAlbum.Models;

namespace PotatoVN.ScreenshotAlbum.Storage;

/// <summary>
/// Thread-safe persistence for <c>settings.json</c> and <c>index.json</c>.
/// Data lives in <c>%UserProfile%\.potatovn-screenshot-album</c> (outside %LocalAppData% so it is
/// not redirected by MSIX LocalCache virtualization).
/// </summary>
internal sealed class AlbumStore
{
    public const string StorageFolderName = ".potatovn-screenshot-album";
    public const string ThumbCacheFolderName = "thumbcache";
    private const string SettingsFileName = "settings.json";
    private const string IndexFileName = "index.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _ioLock = new();
    private List<ScreenshotRecord>? _cache;
    private HashSet<string>? _shaCache;

    public string DataDirectory { get; }
    public string SettingsFilePath { get; }
    public string IndexFilePath { get; }

    public AlbumStore(string? customDataDirectory = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(customDataDirectory)
            ? GetDefaultDataDirectory()
            : customDataDirectory!;
        SettingsFilePath = Path.Combine(DataDirectory, SettingsFileName);
        IndexFilePath = Path.Combine(DataDirectory, IndexFileName);
    }

    public static string GetDefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StorageFolderName);

    public AlbumSettings LoadSettings()
    {
        lock (_ioLock)
        {
            AlbumSettings settings;
            if (!File.Exists(SettingsFilePath))
            {
                settings = new AlbumSettings();
            }
            else
            {
                try
                {
                    string json = File.ReadAllText(SettingsFilePath, Utf8NoBom);
                    settings = string.IsNullOrWhiteSpace(json)
                        ? new AlbumSettings()
                        : JsonSerializer.Deserialize<AlbumSettings>(json, ReadOptions) ?? new AlbumSettings();
                }
                catch
                {
                    settings = new AlbumSettings();
                }
            }

            Normalize(settings);
            return settings;
        }
    }

    public void SaveSettings(AlbumSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_ioLock)
        {
            Normalize(settings);
            string payload = JsonSerializer.Serialize(settings, WriteOptions);
            WriteAtomicLocked(SettingsFilePath, payload);
        }
    }

    public List<ScreenshotRecord> LoadIndex()
    {
        lock (_ioLock)
        {
            EnsureLoadedLocked();
            return _cache!.Select(static r => r.Clone()).ToList();
        }
    }

    public void SaveIndex(IReadOnlyList<ScreenshotRecord> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        lock (_ioLock)
        {
            List<ScreenshotRecord> nextCache = entries.Select(static r => r.Clone()).ToList();
            WriteIndexLocked(nextCache);
            _cache = nextCache;
            RebuildShaCacheLocked();
        }
    }

    public void AddOrUpdateRecord(ScreenshotRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            List<ScreenshotRecord> nextCache = _cache!.Select(static r => r.Clone()).ToList();
            int index = nextCache.FindIndex(r => string.Equals(r.Id, record.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                nextCache[index] = record.Clone();
            }
            else
            {
                nextCache.Add(record.Clone());
            }

            WriteIndexLocked(nextCache);
            _cache = nextCache;
            RebuildShaCacheLocked();
        }
    }

    public void RemoveRecord(string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId))
        {
            return;
        }

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            List<ScreenshotRecord> nextCache = _cache!
                .Where(r => !string.Equals(r.Id, recordId, StringComparison.Ordinal))
                .ToList();
            if (nextCache.Count == _cache!.Count)
            {
                return;
            }

            WriteIndexLocked(nextCache);
            _cache = nextCache;
            RebuildShaCacheLocked();
        }
    }

    public void UpdateRecord(string recordId, Action<ScreenshotRecord> mutator)
    {
        if (string.IsNullOrWhiteSpace(recordId) || mutator is null)
        {
            return;
        }

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            int index = _cache!.FindIndex(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
            if (index < 0)
            {
                return;
            }

            List<ScreenshotRecord> nextCache = _cache!.Select(static r => r.Clone()).ToList();
            mutator(nextCache[index]);
            WriteIndexLocked(nextCache);
            _cache = nextCache;
            RebuildShaCacheLocked();
        }
    }

    public bool HasSha256Prefix(string sha256Prefix)
    {
        if (string.IsNullOrWhiteSpace(sha256Prefix))
        {
            return false;
        }

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            return _shaCache!.Contains(sha256Prefix.ToLowerInvariant());
        }
    }

    /// <summary>
    /// Removes index entries whose archive files no longer exist. This is intentionally a
    /// user-triggered maintenance helper and is never run automatically.
    /// </summary>
    public int PruneMissingFiles(string archiveRoot)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            return 0;
        }

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            var nextCache = new List<ScreenshotRecord>(_cache!.Count);
            int removed = 0;
            foreach (ScreenshotRecord record in _cache!)
            {
                if (IsRecordFileMissing(archiveRoot, record.RelativePath))
                {
                    removed++;
                }
                else
                {
                    nextCache.Add(record);
                }
            }

            if (removed > 0)
            {
                WriteIndexLocked(nextCache);
                _cache = nextCache;
                RebuildShaCacheLocked();
            }

            return removed;
        }
    }

    /// <summary>
    /// Counts index entries whose archive files no longer exist without modifying the index.
    /// </summary>
    public int CountMissingFiles(string archiveRoot) => FindMissingRecordIds(archiveRoot).Count;

    /// <summary>
    /// Returns the record IDs whose archive files no longer exist without modifying the index.
    /// </summary>
    public List<string> FindMissingRecordIds(string archiveRoot)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            return new List<string>();
        }

        lock (_ioLock)
        {
            EnsureLoadedLocked();
            var missing = new List<string>();
            foreach (ScreenshotRecord record in _cache!)
            {
                if (IsRecordFileMissing(archiveRoot, record.RelativePath))
                {
                    missing.Add(record.Id);
                }
            }

            return missing;
        }
    }

    public string ResolveWatchDirectory(AlbumSettings settings)
    {
        if (settings is not null && !string.IsNullOrWhiteSpace(settings.WatchDirectory))
        {
            return settings.WatchDirectory.Trim();
        }

        string? magpieDir = TryReadMagpieScreenshotsDir();
        if (!string.IsNullOrWhiteSpace(magpieDir))
        {
            return magpieDir;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "Screenshots");
    }

    /// <summary>
    /// Removes only the plugin data directory when <paramref name="deleteData"/> is true.
    /// NEVER deletes the user's archived screenshots under <see cref="AlbumSettings.ArchiveRoot"/>.
    /// </summary>
    public void CleanupOnUninstall(bool deleteData)
    {
        lock (_ioLock)
        {
            if (!deleteData)
            {
                TryDeleteFile(SettingsFilePath + ".tmp");
                TryDeleteFile(IndexFilePath + ".tmp");
                _cache = null;
                _shaCache = null;
                return;
            }

            TryDeleteFile(SettingsFilePath);
            TryDeleteFile(SettingsFilePath + ".tmp");
            TryDeleteFile(IndexFilePath);
            TryDeleteFile(IndexFilePath + ".tmp");
            TryDeleteDirectory(Path.Combine(DataDirectory, ThumbCacheFolderName));

            try
            {
                if (Directory.Exists(DataDirectory) && !Directory.EnumerateFileSystemEntries(DataDirectory).Any())
                {
                    Directory.Delete(DataDirectory, recursive: false);
                }
            }
            catch
            {
                // Ignore directory removal failure.
            }

            _cache = null;
            _shaCache = null;
        }
    }

    private string? TryReadMagpieScreenshotsDir()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return null;
            }

            string configPath = Path.Combine(localAppData, "Magpie", "config", "v5", "config.json");
            if (!File.Exists(configPath))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath, Utf8NoBom));
            if (!doc.RootElement.TryGetProperty("profiles", out JsonElement profiles) ||
                profiles.ValueKind != JsonValueKind.Array ||
                profiles.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement first = profiles[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("screenshotsDir", out JsonElement screenshotsDir) ||
                screenshotsDir.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? raw = screenshotsDir.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            return Environment.ExpandEnvironmentVariables(raw.Trim());
        }
        catch
        {
            return null;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_cache is not null && _shaCache is not null)
        {
            return;
        }

        var list = new List<ScreenshotRecord>();
        if (File.Exists(IndexFilePath))
        {
            try
            {
                string json = File.ReadAllText(IndexFilePath, Utf8NoBom);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    AlbumIndexDocument? doc = JsonSerializer.Deserialize<AlbumIndexDocument>(json, ReadOptions);
                    if (doc?.Entries is { Count: > 0 })
                    {
                        list = doc.Entries.Where(static r => r is not null).ToList();
                    }
                }
            }
            catch
            {
                list = new List<ScreenshotRecord>();
            }
        }

        _cache = list;
        RebuildShaCacheLocked();
    }

    private void RebuildShaCacheLocked()
    {
        _shaCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_cache is null)
        {
            return;
        }

        foreach (ScreenshotRecord record in _cache)
        {
            if (!string.IsNullOrWhiteSpace(record.Sha256Prefix))
            {
                _shaCache.Add(record.Sha256Prefix.ToLowerInvariant());
            }
        }
    }

    private void WriteIndexLocked(IReadOnlyList<ScreenshotRecord> entries)
    {
        var document = new AlbumIndexDocument
        {
            Version = AlbumIndexDocument.CurrentVersion,
            Entries = entries as List<ScreenshotRecord> ?? entries.ToList()
        };
        string payload = JsonSerializer.Serialize(document, WriteOptions);
        WriteAtomicLocked(IndexFilePath, payload);
    }

    private static bool IsRecordFileMissing(string archiveRoot, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return true;
        }

        try
        {
            string root = Path.GetFullPath(archiveRoot.Trim());
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Trim()));
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !File.Exists(fullPath);
        }
        catch
        {
            return true;
        }
    }

    private void WriteAtomicLocked(string path, string payload)
    {
        Directory.CreateDirectory(DataDirectory);
        string tempPath = path + ".tmp";

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, Utf8NoBom))
        {
            writer.Write(payload);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static void Normalize(AlbumSettings settings)
    {
        if (settings.Version <= 0)
        {
            settings.Version = AlbumSettings.CurrentVersion;
        }

        if (string.IsNullOrWhiteSpace(settings.ArchiveRoot))
        {
            settings.ArchiveRoot = AlbumSettings.ComputeDefaultArchiveRoot();
        }

        if (string.IsNullOrWhiteSpace(settings.FileNamePatterns))
        {
            settings.FileNamePatterns = AlbumSettings.DefaultFileNamePatterns;
        }

        settings.CapturePreset = settings.CapturePreset?.Trim().ToLowerInvariant() switch
        {
            "magpieandwindowsingame" => CapturePresets.MagpieAndWindowsInGame,
            "custom" => CapturePresets.Custom,
            _ => CapturePresets.MagpieOnly
        };

        if (string.IsNullOrWhiteSpace(settings.UnclassifiedFolderName))
        {
            settings.UnclassifiedFolderName = AlbumSettings.DefaultUnclassifiedFolderName;
        }

        if (string.IsNullOrWhiteSpace(settings.PlaySessionsFilePath))
        {
            settings.PlaySessionsFilePath = AlbumSettings.ComputeDefaultPlaySessionsFilePath();
        }

        if (settings.PostExitGraceSeconds < 0)
        {
            settings.PostExitGraceSeconds = 0;
        }

        if (settings.IgnoredHistorySha256Prefixes is null)
        {
            settings.IgnoredHistorySha256Prefixes = new List<string>();
        }
        else
        {
            settings.IgnoredHistorySha256Prefixes = settings.IgnoredHistorySha256Prefixes
                .Where(static item => !string.IsNullOrWhiteSpace(item))
                .Select(static item => item.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore file-lock errors during cleanup.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
