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
    private string? _lastBackedUpCorruptIndexKey;
    private string? _lastBackedUpCorruptSettingsKey;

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
                    string json = ReadAllTextWithRetry(SettingsFilePath);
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

    public AlbumSettings UpdateSettings(Action<AlbumSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        lock (_ioLock)
        {
            AlbumSettings settings = LoadSettingsStrictLocked();
            Normalize(settings);
            mutator(settings);
            Normalize(settings);
            string payload = JsonSerializer.Serialize(settings, WriteOptions);
            WriteAtomicLocked(SettingsFilePath, payload);
            return settings;
        }
    }

    public List<ScreenshotRecord> LoadIndex()
    {
        lock (_ioLock)
        {
            if (!TryEnsureLoadedLocked())
            {
                return new List<ScreenshotRecord>();
            }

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

    public void AddOrUpdateRecord(ScreenshotRecord record, IReadOnlyCollection<string>? removeRecordIds = null)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_ioLock)
        {
            EnsureLoadedForWriteLocked();
            List<ScreenshotRecord> nextCache = _cache!.Select(static r => r.Clone()).ToList();
            if (removeRecordIds is { Count: > 0 })
            {
                var removeSet = new HashSet<string>(removeRecordIds, StringComparer.Ordinal);
                nextCache.RemoveAll(r =>
                    removeSet.Contains(r.Id) &&
                    !string.Equals(r.Id, record.Id, StringComparison.Ordinal));
            }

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
            EnsureLoadedForWriteLocked();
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
            EnsureLoadedForWriteLocked();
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
            if (!TryEnsureLoadedLocked())
            {
                return false;
            }

            return _shaCache!.Contains(sha256Prefix.ToLowerInvariant());
        }
    }

    public List<ScreenshotRecord> FindRecordsBySha256Prefix(string sha256Prefix)
    {
        if (string.IsNullOrWhiteSpace(sha256Prefix))
        {
            return new List<ScreenshotRecord>();
        }

        string normalized = sha256Prefix.Trim().ToLowerInvariant();
        lock (_ioLock)
        {
            if (!TryEnsureLoadedLocked() || !_shaCache!.Contains(normalized))
            {
                return new List<ScreenshotRecord>();
            }

            return _cache!
                .Where(r => !string.IsNullOrWhiteSpace(r.Sha256Prefix) &&
                            string.Equals(r.Sha256Prefix.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                .Select(static r => r.Clone())
                .ToList();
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

        List<(string Id, string? RelativePath)> snapshot;
        lock (_ioLock)
        {
            EnsureLoadedForWriteLocked();
            snapshot = _cache!.Select(static r => (r.Id, (string?)r.RelativePath)).ToList();
        }

        var missingById = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach ((string id, string? relativePath) in snapshot)
        {
            if (IsRecordFileMissing(archiveRoot, relativePath))
            {
                missingById[id] = relativePath;
            }
        }

        if (missingById.Count == 0)
        {
            return 0;
        }

        lock (_ioLock)
        {
            EnsureLoadedForWriteLocked();
            var nextCache = new List<ScreenshotRecord>(_cache!.Count);
            int removed = 0;
            foreach (ScreenshotRecord record in _cache!)
            {
                if (missingById.TryGetValue(record.Id, out string? checkedPath) &&
                    string.Equals(checkedPath, record.RelativePath, StringComparison.OrdinalIgnoreCase))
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
    public int CountMissingFiles(string archiveRoot, CancellationToken ct = default) =>
        FindMissingRecordIds(archiveRoot, ct).Count;

    /// <summary>
    /// Returns the record IDs whose archive files no longer exist without modifying the index.
    /// </summary>
    public List<string> FindMissingRecordIds(string archiveRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            return new List<string>();
        }

        List<(string Id, string? RelativePath)> snapshot;
        lock (_ioLock)
        {
            if (!TryEnsureLoadedLocked())
            {
                return new List<string>();
            }

            snapshot = _cache!.Select(static r => (r.Id, (string?)r.RelativePath)).ToList();
        }

        var missing = new List<string>();
        foreach ((string id, string? relativePath) in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            if (IsRecordFileMissing(archiveRoot, relativePath))
            {
                missing.Add(id);
            }
        }

        return missing;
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

    private AlbumSettings LoadSettingsStrictLocked()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return new AlbumSettings();
        }

        string json = ReadAllTextWithRetry(SettingsFilePath);
        if (string.IsNullOrWhiteSpace(json))
        {
            var info = new FileInfo(SettingsFilePath);
            if (info.Length == 0)
            {
                return new AlbumSettings();
            }

            TryBackupCorruptFileOnce(SettingsFilePath, ref _lastBackedUpCorruptSettingsKey);
            throw new InvalidDataException("配置文件内容异常，已备份原文件并拒绝覆盖写入");
        }

        try
        {
            return JsonSerializer.Deserialize<AlbumSettings>(json, ReadOptions) ?? new AlbumSettings();
        }
        catch (JsonException ex)
        {
            TryBackupCorruptFileOnce(SettingsFilePath, ref _lastBackedUpCorruptSettingsKey);
            throw new InvalidDataException("配置文件格式损坏，已备份原文件并拒绝覆盖写入", ex);
        }
    }

    private bool TryEnsureLoadedLocked()
    {
        if (_cache is not null && _shaCache is not null)
        {
            return true;
        }

        try
        {
            EnsureLoadedForWriteLocked();
            return true;
        }
        catch
        {
            // Keep _cache null so transient read/lock errors will retry on the next access
            // instead of poisoning memory with an empty index.
            _cache = null;
            _shaCache = null;
            return false;
        }
    }

    private void EnsureLoadedForWriteLocked()
    {
        if (_cache is not null && _shaCache is not null)
        {
            return;
        }

        var list = new List<ScreenshotRecord>();
        if (File.Exists(IndexFilePath))
        {
            string json = ReadAllTextWithRetry(IndexFilePath);
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    AlbumIndexDocument? doc = JsonSerializer.Deserialize<AlbumIndexDocument>(json, ReadOptions);
                    if (doc is null)
                    {
                        TryBackupCorruptFileOnce(IndexFilePath, ref _lastBackedUpCorruptIndexKey);
                        throw new InvalidDataException("索引文件内容为空对象，已备份原文件并拒绝覆盖写入");
                    }

                    if (doc.Entries is { Count: > 0 })
                    {
                        list = doc.Entries.Where(static r => r is not null).ToList();
                    }
                }
                catch (JsonException ex)
                {
                    TryBackupCorruptFileOnce(IndexFilePath, ref _lastBackedUpCorruptIndexKey);
                    throw new InvalidDataException("索引文件格式损坏，已备份原文件并拒绝覆盖写入", ex);
                }
            }
            else
            {
                var info = new FileInfo(IndexFilePath);
                if (info.Length > 0)
                {
                    TryBackupCorruptFileOnce(IndexFilePath, ref _lastBackedUpCorruptIndexKey);
                    throw new InvalidDataException("索引文件内容异常，已备份原文件并拒绝覆盖写入");
                }
            }
        }

        _cache = list;
        RebuildShaCacheLocked();
    }

    private static string ReadAllTextWithRetry(string path)
    {
        int[] delaysMs = { 25, 75 };
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (attempt < delaysMs.Length &&
                                       (ex is IOException || ex is UnauthorizedAccessException))
            {
                Thread.Sleep(delaysMs[attempt]);
            }
        }
    }

    private static void TryBackupCorruptFileOnce(string path, ref string? lastBackedUpKey)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0)
            {
                return;
            }

            string key = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            if (string.Equals(lastBackedUpKey, key, StringComparison.Ordinal))
            {
                return;
            }

            string backupPath = $"{path}.corrupt.{DateTime.Now:yyyyMMdd_HHmmss}.bak";
            if (!File.Exists(backupPath))
            {
                File.Copy(path, backupPath, overwrite: false);
            }

            lastBackedUpKey = key;
        }
        catch
        {
            // Best-effort backup only.
        }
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
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string? pendingTempPath = tempPath;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(payload);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            int[] delaysMs = { 25, 75 };
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    pendingTempPath = null;
                    break;
                }
                catch (Exception ex) when (attempt < delaysMs.Length &&
                                           (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(delaysMs[attempt]);
                }
            }
        }
        finally
        {
            if (pendingTempPath is not null)
            {
                TryDeleteFile(pendingTempPath);
            }
        }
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
