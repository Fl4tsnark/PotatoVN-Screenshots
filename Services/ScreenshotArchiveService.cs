using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Storage;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Safely archives Magpie screenshots into the per-game album tree with cross-volume safety,
/// half-written PNG protection, SHA-256 de-duplication and collision-free naming.
/// </summary>
internal sealed class ScreenshotArchiveService
{
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] IendChunk = { 0x49, 0x45, 0x4E, 0x44 };

    private static readonly HashSet<string> KnownSources = new(StringComparer.Ordinal)
    {
        AttributionSources.LiveSession,
        AttributionSources.ProcessMatch,
        AttributionSources.PlaySessionsHistory,
        AttributionSources.DailyPlayTimeHistory,
        AttributionSources.FileNameMatch,
        AttributionSources.Manual,
        AttributionSources.Unclassified
    };

    private static readonly string[] KnownOtherToolScreenshotPrefixes =
    {
        "屏幕截图",
        "Screenshot",
        "PixPin_",
        "Snipaste_",
        "ShareX_",
        "QQ截图",
        "微信截图",
        "Capture",
        "Clipboard"
    };

    private static readonly Regex TrailingDuplicateCounterRegex = new(
        @"\s*\(\d+\)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly AlbumStore _store;
    private readonly Action<InfoBarSeverity, string> _log;
    private readonly SemaphoreSlim _transferGate = new(1, 1);

    public ScreenshotArchiveService(AlbumStore store, Action<InfoBarSeverity, string> log)
    {
        _store = store;
        _log = log;
    }

    public event Action<ScreenshotRecord>? ScreenshotArchived;

    public event Action? IndexChanged;

    public Task<ScreenshotRecord?> ArchiveFileAsync(
        string sourcePath,
        HostGameInfo? game,
        string attributionSource,
        AlbumSettings settings,
        CancellationToken ct,
        bool isBatchHistorical = false)
    {
        return Task.Run<ScreenshotRecord?>(async () =>
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || settings is null || string.IsNullOrWhiteSpace(settings.ArchiveRoot))
            {
                return null;
            }

            try
            {
                if (IsPathInsideDirectory(sourcePath, settings.ArchiveRoot))
                {
                    _log(
                        InfoBarSeverity.Warning,
                        $"源文件已位于归档目录内，已跳过以避免递归归档: {Path.GetFileName(sourcePath)}");
                    return null;
                }

                if (!await WaitForFileReadyAsync(sourcePath, ct, isBatchHistorical).ConfigureAwait(false))
                {
                    _log(InfoBarSeverity.Warning, $"文件未就绪，跳过归档: {Path.GetFileName(sourcePath)}");
                    return null;
                }

                string sha256Prefix = await ComputeSha256PrefixAsync(sourcePath, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(sha256Prefix))
                {
                    return null;
                }

                if (HasLiveArchivedSha256(sha256Prefix, settings.ArchiveRoot, out _))
                {
                    _log(InfoBarSeverity.Informational, $"检测到重复截图，已跳过: {Path.GetFileName(sourcePath)}");
                    return null;
                }

                var sourceInfo = new FileInfo(sourcePath);
                long fileSize = sourceInfo.Length;
                DateTimeOffset capturedAt = ResolveCapturedAt(sourceInfo);
                string extension = NormalizeExtension(sourcePath);
                string folderName = game is not null
                    ? HostGameCatalog.SanitizeFolderName(game.DisplayName, game.Uuid)
                    : settings.UnclassifiedFolderName;
                string baseName = capturedAt.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

                await _transferGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (HasLiveArchivedSha256(sha256Prefix, settings.ArchiveRoot, out List<string> staleRecordIds))
                    {
                        _log(InfoBarSeverity.Informational, $"检测到重复截图，已跳过: {Path.GetFileName(sourcePath)}");
                        return null;
                    }

                    (string destFullPath, string destFileName) =
                        AllocateDestination(settings.ArchiveRoot.Trim(), folderName, baseName, extension);

                    string tempPath = destFullPath + ".tmp";
                    string? pendingTempPath = tempPath;
                    try
                    {
                        File.Copy(sourcePath, tempPath, overwrite: true);

                        try
                        {
                            File.SetLastWriteTimeUtc(tempPath, sourceInfo.LastWriteTimeUtc);
                        }
                        catch
                        {
                            // Preserving timestamps is best-effort.
                        }

                        long tempLength = new FileInfo(tempPath).Length;
                        if (tempLength != fileSize)
                        {
                            _log(InfoBarSeverity.Warning, $"复制校验失败（长度不一致），已放弃: {Path.GetFileName(sourcePath)}");
                            return null;
                        }

                        try
                        {
                            File.Move(tempPath, destFullPath, overwrite: false);
                            pendingTempPath = null;
                        }
                        catch (IOException ex)
                        {
                            _log(InfoBarSeverity.Warning, $"目标文件移动失败: {Path.GetFileName(sourcePath)} - {ex.Message}");
                            return null;
                        }
                    }
                    finally
                    {
                        if (pendingTempPath is not null)
                        {
                            SafeDeleteFile(pendingTempPath);
                        }
                    }

                    var record = new ScreenshotRecord
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        GameUuid = game?.Uuid.ToString("D"),
                        GameNameSnapshot = game?.DisplayName ?? settings.UnclassifiedFolderName,
                        RelativePath = Path.Combine(folderName, destFileName),
                        OriginalFileName = Path.GetFileName(sourcePath),
                        OriginalSourceDirectory = Path.GetDirectoryName(Path.GetFullPath(sourcePath)),
                        CapturedAt = capturedAt,
                        ArchivedAt = DateTimeOffset.Now,
                        FileSize = fileSize,
                        Sha256Prefix = sha256Prefix,
                        AttributionSource = NormalizeAttribution(attributionSource),
                        IsFavorite = false,
                        Note = null
                    };

                    try
                    {
                        _store.AddOrUpdateRecord(record, staleRecordIds.Count > 0 ? staleRecordIds : null);
                    }
                    catch
                    {
                        SafeDeleteFile(destFullPath);
                        throw;
                    }

                    if (settings.IsMoveMode)
                    {
                        try
                        {
                            File.Delete(sourcePath);
                        }
                        catch (Exception ex)
                        {
                            _log(InfoBarSeverity.Warning, $"删除源文件失败（归档已完成）: {Path.GetFileName(sourcePath)} - {ex.Message}");
                        }
                    }

                    RaiseArchived(record);
                    RaiseIndexChanged();
                    _log(InfoBarSeverity.Success, $"已归档截图: {record.RelativePath}");
                    return record;
                }
                finally
                {
                    _transferGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"归档截图失败: {Path.GetFileName(sourcePath)} - {ex.Message}");
                return null;
            }
        }, ct);
    }

    public Task<(bool Restored, string? DestinationPath, string? Error)> RestoreRecordToSourceAsync(
        string recordId,
        AlbumSettings settings,
        bool addToIgnoredHistory = true,
        CancellationToken ct = default)
    {
        return Task.Run<(bool Restored, string? DestinationPath, string? Error)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(recordId))
            {
                return (false, null, "记录不存在");
            }

            if (settings is null || string.IsNullOrWhiteSpace(settings.ArchiveRoot))
            {
                return (false, null, "归档目录未配置");
            }

            await _transferGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ScreenshotRecord? record = _store.LoadIndex()
                    .FirstOrDefault(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
                if (record is null)
                {
                    return (false, null, "记录不存在");
                }

                string archiveRoot = settings.ArchiveRoot.Trim();
                string? archivedPath = ResolveArchiveFilePath(archiveRoot, record.RelativePath);
                if (string.IsNullOrWhiteSpace(archivedPath) || !File.Exists(archivedPath))
                {
                    return (false, null, "归档文件不存在");
                }

                string destinationDirectory = ResolveRestoreDirectory(record, settings, archiveRoot);
                Directory.CreateDirectory(destinationDirectory);

                string fallbackFileName = Path.GetFileName(archivedPath);
                string requestedFileName = !string.IsNullOrWhiteSpace(record.OriginalFileName)
                    ? record.OriginalFileName
                    : fallbackFileName;
                string fileName = SanitizeFileName(requestedFileName);
                if (string.IsNullOrEmpty(fileName))
                {
                    fileName = SanitizeFileName(fallbackFileName);
                }

                if (string.IsNullOrEmpty(fileName))
                {
                    fileName = "screenshot" + NormalizeExtension(archivedPath);
                }

                string destinationPath = AllocateRestoreDestinationPath(destinationDirectory, fileName);
                var archivedInfo = new FileInfo(archivedPath);
                long expectedSize = archivedInfo.Length;
                DateTime creationTimeUtc = archivedInfo.CreationTimeUtc;
                DateTime lastWriteTimeUtc = archivedInfo.LastWriteTimeUtc;

                Plugin.Watcher?.SuppressPathBriefly(destinationPath, TimeSpan.FromSeconds(10));
                MoveRestoredFile(
                    archivedPath,
                    destinationPath,
                    destinationDirectory,
                    expectedSize,
                    creationTimeUtc,
                    lastWriteTimeUtc,
                    () => Plugin.Watcher?.SuppressPathBriefly(destinationPath, TimeSpan.FromSeconds(10)));
                Plugin.Watcher?.SuppressPathBriefly(destinationPath, TimeSpan.FromSeconds(10));

                _store.RemoveRecord(record.Id);

                if (addToIgnoredHistory && !string.IsNullOrWhiteSpace(record.Sha256Prefix))
                {
                    try
                    {
                        string key = record.Sha256Prefix.Trim().ToLowerInvariant();
                        _store.UpdateSettings(latestSettings =>
                        {
                            latestSettings.IgnoredHistorySha256Prefixes ??= new List<string>();
                            bool exists = latestSettings.IgnoredHistorySha256Prefixes.Any(prefix =>
                                string.Equals(prefix?.Trim(), key, StringComparison.OrdinalIgnoreCase));
                            if (!exists)
                            {
                                latestSettings.IgnoredHistorySha256Prefixes.Add(key);
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        _log(InfoBarSeverity.Warning, $"更新忽略列表失败: {ex.Message}");
                    }
                }

                RaiseIndexChanged();
                _log(InfoBarSeverity.Success, $"已移回原目录: {destinationPath}");
                return (true, destinationPath, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"移回原目录失败: {ex.Message}");
                return (false, null, ex.Message);
            }
            finally
            {
                _transferGate.Release();
            }
        }, ct);
    }

    public Task<(bool Success, string? Error)> ReassignRecordAsync(
        string recordId,
        HostGameInfo? newGame,
        AlbumSettings settings)
    {
        return Task.Run<(bool Success, string? Error)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(recordId))
            {
                return (false, "记录不存在");
            }

            if (settings is null || string.IsNullOrWhiteSpace(settings.ArchiveRoot))
            {
                return (false, "归档目录未配置");
            }

            await _transferGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ScreenshotRecord? record = _store.LoadIndex()
                    .FirstOrDefault(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
                if (record is null)
                {
                    return (false, "记录不存在");
                }

                string root = settings.ArchiveRoot.Trim();
                string? oldFullPath = ResolveArchiveFilePath(root, record.RelativePath);
                if (string.IsNullOrWhiteSpace(oldFullPath))
                {
                    _log(InfoBarSeverity.Warning, "重新归类截图失败: 归档路径无效");
                    return (false, "归档路径无效");
                }

                string newFolder = newGame is not null
                    ? HostGameCatalog.SanitizeFolderName(newGame.DisplayName, newGame.Uuid)
                    : settings.UnclassifiedFolderName;

                string currentFolder = Path.GetDirectoryName(record.RelativePath) ?? string.Empty;
                string currentFileName = Path.GetFileName(record.RelativePath);
                string? movedFromPath = null;
                string? movedToPath = null;

                if (!string.Equals(currentFolder, newFolder, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(oldFullPath))
                    {
                        string baseName = Path.GetFileNameWithoutExtension(currentFileName);
                        string extension = Path.GetExtension(currentFileName);
                        (string destFullPath, string destFileName) = AllocateDestination(root, newFolder, baseName, extension);
                        try
                        {
                            File.Move(oldFullPath, destFullPath);
                            movedFromPath = oldFullPath;
                            movedToPath = destFullPath;
                        }
                        catch (Exception ex)
                        {
                            _log(InfoBarSeverity.Warning, $"重新归类截图失败: {ex.Message}");
                            return (false, ex.Message);
                        }

                        currentFileName = destFileName;
                    }

                    record.RelativePath = Path.Combine(newFolder, currentFileName);
                }

                record.GameUuid = newGame?.Uuid.ToString("D");
                record.GameNameSnapshot = newGame?.DisplayName ?? settings.UnclassifiedFolderName;
                record.AttributionSource = AttributionSources.Manual;

                try
                {
                    _store.AddOrUpdateRecord(record);
                }
                catch (Exception ex)
                {
                    if (movedFromPath is not null && movedToPath is not null)
                    {
                        try
                        {
                            if (File.Exists(movedToPath) && !File.Exists(movedFromPath))
                            {
                                File.Move(movedToPath, movedFromPath);
                            }
                        }
                        catch
                        {
                            // Best-effort rollback only.
                        }
                    }

                    _log(InfoBarSeverity.Warning, $"重新归类截图失败: {ex.Message}");
                    return (false, ex.Message);
                }

                RaiseIndexChanged();
                _log(InfoBarSeverity.Success, $"已将截图重新归类: {record.RelativePath}");
                return (true, (string?)null);
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"重新归类截图失败: {ex.Message}");
                return (false, ex.Message);
            }
            finally
            {
                _transferGate.Release();
            }
        });
    }

    public Task<(bool Success, string? Error)> DeleteRecordAsync(
        string recordId,
        AlbumSettings settings,
        bool deleteFile)
    {
        return Task.Run<(bool Success, string? Error)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(recordId))
            {
                return (false, "记录不存在");
            }

            await _transferGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ScreenshotRecord? record = _store.LoadIndex()
                    .FirstOrDefault(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
                if (record is null)
                {
                    return (false, "记录不存在");
                }

                if (deleteFile)
                {
                    if (settings is null || string.IsNullOrWhiteSpace(settings.ArchiveRoot))
                    {
                        return (false, "归档目录未配置");
                    }

                    string? fullPath = ResolveArchiveFilePath(settings.ArchiveRoot.Trim(), record.RelativePath);
                    if (string.IsNullOrWhiteSpace(fullPath))
                    {
                        _log(InfoBarSeverity.Warning, "删除截图文件失败: 归档路径无效");
                        return (false, "归档路径无效");
                    }

                    if (File.Exists(fullPath))
                    {
                        try
                        {
                            File.Delete(fullPath);
                        }
                        catch (Exception ex)
                        {
                            _log(InfoBarSeverity.Warning, $"删除截图文件失败: {ex.Message}");
                            return (false, ex.Message);
                        }
                    }
                }

                try
                {
                    _store.RemoveRecord(recordId);
                }
                catch (Exception ex)
                {
                    _log(InfoBarSeverity.Warning, $"删除截图记录失败: {ex.Message}");
                    return (false, ex.Message);
                }

                RaiseIndexChanged();
                return (true, (string?)null);
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"删除截图记录失败: {ex.Message}");
                return (false, ex.Message);
            }
            finally
            {
                _transferGate.Release();
            }
        });
    }

    public Task<(bool Success, string? Error)> DeleteRecordAsync(
        string recordId,
        bool deletePhysicalFile,
        AlbumSettings settings)
        => DeleteRecordAsync(recordId, settings, deletePhysicalFile);

    public Task<(bool Success, string? Error)> SetFavoriteAsync(string recordId, bool isFavorite)
    {
        return Task.Run<(bool Success, string? Error)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(recordId))
            {
                return (false, "记录不存在");
            }

            await _transferGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool updated = false;
                _store.UpdateRecord(recordId, record =>
                {
                    updated = true;
                    record.IsFavorite = isFavorite;
                });

                if (!updated)
                {
                    return (false, "记录不存在");
                }

                RaiseIndexChanged();
                return (true, (string?)null);
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"更新截图收藏状态失败: {ex.Message}");
                return (false, ex.Message);
            }
            finally
            {
                _transferGate.Release();
            }
        });
    }

    public Task<(bool Success, string? Error)> SetNoteAsync(string recordId, string? note)
    {
        return Task.Run<(bool Success, string? Error)>(async () =>
        {
            if (string.IsNullOrWhiteSpace(recordId))
            {
                return (false, "记录不存在");
            }

            await _transferGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool updated = false;
                _store.UpdateRecord(recordId, record =>
                {
                    updated = true;
                    record.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
                });

                if (!updated)
                {
                    return (false, "记录不存在");
                }

                RaiseIndexChanged();
                return (true, (string?)null);
            }
            catch (Exception ex)
            {
                _log(InfoBarSeverity.Warning, $"更新截图备注失败: {ex.Message}");
                return (false, ex.Message);
            }
            finally
            {
                _transferGate.Release();
            }
        });
    }

    public async Task UpdateRecordMetadataAsync(
        string recordId,
        bool? isFavorite = null,
        string? note = null,
        bool clearNote = false)
    {
        if (string.IsNullOrWhiteSpace(recordId))
        {
            return;
        }

        if (isFavorite.HasValue)
        {
            await SetFavoriteAsync(recordId, isFavorite.Value).ConfigureAwait(false);
        }

        if (clearNote || note is not null)
        {
            await SetNoteAsync(recordId, clearNote ? null : note).ConfigureAwait(false);
        }
    }

    public static bool MatchesWildcardPatterns(string fileName, string patternList)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(patternList))
        {
            return false;
        }

        foreach (string rawPattern in patternList.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string pattern = rawPattern.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            try
            {
                if (Regex.IsMatch(fileName, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore malformed patterns.
            }
        }

        return false;
    }

    public static bool IsSupportedImageFileName(string fileName) =>
        MatchesWildcardPatterns(fileName, AlbumSettings.WindowsNativeFileNamePatterns);

    public static bool IsKnownOtherToolScreenshot(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        foreach (string prefix in KnownOtherToolScreenshotPrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static HostGameInfo? TryMatchGameByFileName(string fileName, IReadOnlyList<HostGameInfo> games)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            games is null ||
            games.Count == 0 ||
            !IsSupportedImageFileName(fileName) ||
            fileName.StartsWith("Magpie_", StringComparison.OrdinalIgnoreCase) ||
            IsKnownOtherToolScreenshot(fileName))
        {
            return null;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        while (TrailingDuplicateCounterRegex.IsMatch(stem))
        {
            stem = TrailingDuplicateCounterRegex.Replace(stem, string.Empty);
        }

        string normalizedStem = NormalizeFileNameMatchText(stem);
        if (normalizedStem.Length < 2)
        {
            return null;
        }

        HostGameInfo? exactMatch = null;
        int exactMatchCount = 0;
        foreach (HostGameInfo game in games)
        {
            if (game is null || game.Uuid == Guid.Empty)
            {
                continue;
            }

            if (MatchesNormalizedGameName(normalizedStem, game))
            {
                exactMatch = game;
                exactMatchCount++;
                if (exactMatchCount > 1)
                {
                    return null;
                }
            }
        }

        if (exactMatch is not null)
        {
            return exactMatch;
        }

        if (normalizedStem.Length < 4)
        {
            return null;
        }

        HostGameInfo? containmentMatch = null;
        int containmentMatchCount = 0;
        foreach (HostGameInfo game in games)
        {
            if (game is null || game.Uuid == Guid.Empty)
            {
                continue;
            }

            if (ContainsNormalizedGameName(normalizedStem, game))
            {
                containmentMatch = game;
                containmentMatchCount++;
                if (containmentMatchCount > 1)
                {
                    return null;
                }
            }
        }

        return containmentMatch;
    }

    private static bool MatchesNormalizedGameName(string normalizedStem, HostGameInfo game)
    {
        return string.Equals(NormalizeFileNameMatchText(game.DisplayName), normalizedStem, StringComparison.Ordinal) ||
               string.Equals(NormalizeFileNameMatchText(game.ChineseName), normalizedStem, StringComparison.Ordinal) ||
               string.Equals(NormalizeFileNameMatchText(game.OriginalName), normalizedStem, StringComparison.Ordinal);
    }

    private static bool ContainsNormalizedGameName(string normalizedStem, HostGameInfo game)
    {
        return ContainsNormalizedName(normalizedStem, game.DisplayName) ||
               ContainsNormalizedName(normalizedStem, game.ChineseName) ||
               ContainsNormalizedName(normalizedStem, game.OriginalName);
    }

    private static bool ContainsNormalizedName(string normalizedStem, string? gameName)
    {
        string normalizedGameName = NormalizeFileNameMatchText(gameName);
        if (normalizedGameName.Length < 4)
        {
            return false;
        }

        return normalizedStem.Contains(normalizedGameName, StringComparison.Ordinal) ||
               normalizedGameName.Contains(normalizedStem, StringComparison.Ordinal);
    }

    private static string NormalizeFileNameMatchText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(normalized.Length);
        foreach (char character in normalized)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString().ToLowerInvariant();
    }

    private static async Task<bool> WaitForFileReadyAsync(
        string path,
        CancellationToken ct,
        bool isBatchHistorical)
    {
        long lastSize = -1;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(path))
            {
                // Settled historical files can be accepted on the first exclusive probe. If the
                // probe succeeds, no writer holds the file and a second size sample adds no value.
                // Historical PNGs that have been untouched for >= 30s and pass an exclusive open
                // probe are accepted even if an external tool (e.g. emulator) omitted the IEND
                // trailer, while live captures keep the strict two-sample + IEND path below.
                if (attempt == 0 && isBatchHistorical &&
                    TryProbeExclusive(path, out long exclusiveSize) &&
                    exclusiveSize > 0 &&
                    (!IsPngExtension(path) || IsPngComplete(path) || IsSettledHistoricalFile(path)))
                {
                    return true;
                }

                try
                {
                    long size;
                    using (var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        size = probe.Length;
                    }

                    if (size > 0 && size == lastSize)
                    {
                        if (!IsPngExtension(path) || IsPngComplete(path))
                        {
                            return true;
                        }
                    }

                    lastSize = size;
                }
                catch (IOException)
                {
                    // File still locked by the writer; retry.
                }
                catch (UnauthorizedAccessException)
                {
                    // Transiently unavailable; retry.
                }
            }

            int delayMs = Math.Min(800, 150 + (attempt * 60));
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static bool TryProbeExclusive(string path, out long size)
    {
        size = 0;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            size = probe.Length;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSettledHistoricalFile(string path)
    {
        try
        {
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
            return (DateTime.UtcNow - lastWriteUtc) >= TimeSpan.FromSeconds(30);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPngExtension(string path)
        => string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase);

    private static bool IsPngComplete(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 20)
            {
                return false;
            }

            byte[] signature = new byte[PngSignature.Length];
            if (stream.Read(signature, 0, signature.Length) != signature.Length)
            {
                return false;
            }

            for (int i = 0; i < PngSignature.Length; i++)
            {
                if (signature[i] != PngSignature[i])
                {
                    return false;
                }
            }

            long tailLength = Math.Min(64, stream.Length);
            stream.Seek(-tailLength, SeekOrigin.End);
            byte[] tail = new byte[tailLength];
            int read = stream.Read(tail, 0, tail.Length);
            if (read <= 0)
            {
                return false;
            }

            for (int i = 0; i <= read - IendChunk.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < IendChunk.Length; j++)
                {
                    if (tail[i + j] != IendChunk[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<string> ComputeSha256HexAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static async Task<string> ComputeSha256PrefixAsync(string path, CancellationToken ct)
    {
        string fullHash = await ComputeSha256HexAsync(path, ct).ConfigureAwait(false);
        return fullHash.Length <= 16 ? fullHash : fullHash[..16];
    }

    internal static string? ResolveArchiveFilePath(string? archiveRoot, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        try
        {
            string root = Path.GetFullPath(archiveRoot.Trim());
            string fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Trim()));
            return IsPathInsideDirectory(fullPath, root) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    internal static DateTimeOffset ResolveCapturedAt(FileInfo info)
    {
        DateTime created = info.CreationTimeUtc;
        DateTime modified = info.LastWriteTimeUtc;

        DateTime chosen;
        bool createdValid = IsPlausibleTimestamp(created);
        bool modifiedValid = IsPlausibleTimestamp(modified);
        if (createdValid && modifiedValid)
        {
            chosen = created <= modified ? created : modified;
        }
        else if (createdValid)
        {
            chosen = created;
        }
        else if (modifiedValid)
        {
            chosen = modified;
        }
        else
        {
            chosen = DateTime.UtcNow;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(chosen, DateTimeKind.Utc)).ToLocalTime();
    }

    private static bool IsPlausibleTimestamp(DateTime value)
        => value.Year is >= 2000 and <= 2100;

    private static (string FullPath, string FileName) AllocateDestination(
        string archiveRoot,
        string folderName,
        string baseName,
        string extension)
    {
        string directory = Path.Combine(archiveRoot, folderName);
        Directory.CreateDirectory(directory);

        string candidateName = baseName + extension;
        string candidatePath = Path.Combine(directory, candidateName);
        if (!File.Exists(candidatePath) && !Directory.Exists(candidatePath))
        {
            return (candidatePath, candidateName);
        }

        for (int index = 1; index <= 999; index++)
        {
            candidateName = baseName + "_" + index.ToString("00", CultureInfo.InvariantCulture) + extension;
            candidatePath = Path.Combine(directory, candidateName);
            if (!File.Exists(candidatePath) && !Directory.Exists(candidatePath))
            {
                return (candidatePath, candidateName);
            }
        }

        candidateName = baseName + "_" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + extension;
        candidatePath = Path.Combine(directory, candidateName);
        return (candidatePath, candidateName);
    }

    private string ResolveRestoreDirectory(ScreenshotRecord record, AlbumSettings settings, string archiveRoot)
    {
        string? originalDirectory = record.OriginalSourceDirectory?.Trim();
        if (!string.IsNullOrWhiteSpace(originalDirectory) &&
            !IsPathInsideOrEqualDirectory(originalDirectory, archiveRoot))
        {
            return originalDirectory;
        }

        return _store.ResolveWatchDirectory(settings);
    }

    private static string AllocateRestoreDestinationPath(string destinationDirectory, string fileName)
    {
        string candidatePath = Path.Combine(destinationDirectory, fileName);
        if (!File.Exists(candidatePath) && !Directory.Exists(candidatePath))
        {
            return candidatePath;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "screenshot";
        }

        for (int index = 2; index <= 9999; index++)
        {
            string candidateName = $"{stem} ({index.ToString(CultureInfo.InvariantCulture)}){extension}";
            candidatePath = Path.Combine(destinationDirectory, candidateName);
            if (!File.Exists(candidatePath) && !Directory.Exists(candidatePath))
            {
                return candidatePath;
            }
        }

        string uniqueName = $"{stem} ({DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture)}){extension}";
        return Path.Combine(destinationDirectory, uniqueName);
    }

    private static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return string.Empty;
        }

        string leafName = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(leafName))
        {
            return string.Empty;
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(leafName.Length);
        foreach (char character in leafName)
        {
            builder.Append(Array.IndexOf(invalidChars, character) >= 0 ? '_' : character);
        }

        return builder.ToString().TrimEnd(' ', '.');
    }

    internal bool HasLiveArchivedSha256(string sha256Prefix, string archiveRoot) =>
        HasLiveArchivedSha256(sha256Prefix, archiveRoot, out _);

    private bool HasLiveArchivedSha256(
        string sha256Prefix,
        string archiveRoot,
        out List<string> staleRecordIds)
    {
        staleRecordIds = new List<string>();
        if (string.IsNullOrWhiteSpace(sha256Prefix))
        {
            return false;
        }

        List<ScreenshotRecord> matches = _store.FindRecordsBySha256Prefix(sha256Prefix);
        if (matches.Count == 0)
        {
            return false;
        }

        // If the archive root directory itself is unavailable (e.g. unplugged drive),
        // treat indexed entries as live so we never treat them as deleted.
        if (string.IsNullOrWhiteSpace(archiveRoot) || !Directory.Exists(archiveRoot))
        {
            return true;
        }

        foreach (ScreenshotRecord match in matches)
        {
            string? resolved = ResolveArchiveFilePath(archiveRoot, match.RelativePath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                staleRecordIds.Clear();
                return true;
            }

            if (!string.IsNullOrWhiteSpace(match.Id))
            {
                staleRecordIds.Add(match.Id);
            }
        }

        return false;
    }

    private static void MoveRestoredFile(
        string sourcePath,
        string destinationPath,
        string destinationDirectory,
        long expectedSize,
        DateTime creationTimeUtc,
        DateTime lastWriteTimeUtc,
        Action? beforeFinalMove = null)
    {
        string? sourceRoot = Path.GetPathRoot(sourcePath);
        string? destinationRoot = Path.GetPathRoot(destinationPath);
        if (string.Equals(sourceRoot, destinationRoot, StringComparison.OrdinalIgnoreCase))
        {
            beforeFinalMove?.Invoke();
            File.Move(sourcePath, destinationPath, overwrite: false);
            ApplyTimestampsBestEffort(destinationPath, creationTimeUtc, lastWriteTimeUtc);
            return;
        }

        string tempPath = Path.Combine(
            destinationDirectory,
            $".restore-{Guid.NewGuid():N}.tmp");
        string? pendingTempPath = tempPath;
        try
        {
            File.Copy(sourcePath, tempPath, overwrite: false);
            long copiedSize = new FileInfo(tempPath).Length;
            if (copiedSize != expectedSize)
            {
                throw new IOException("复制校验失败（长度不一致）");
            }

            ApplyTimestampsBestEffort(tempPath, creationTimeUtc, lastWriteTimeUtc);
            beforeFinalMove?.Invoke();
            File.Move(tempPath, destinationPath, overwrite: false);
            pendingTempPath = null;
            ApplyTimestampsBestEffort(destinationPath, creationTimeUtc, lastWriteTimeUtc);
        }
        finally
        {
            if (pendingTempPath is not null)
            {
                SafeDeleteFile(pendingTempPath);
            }
        }

        try
        {
            File.Delete(sourcePath);
        }
        catch (Exception ex)
        {
            SafeDeleteFile(destinationPath);
            throw new IOException($"无法移除归档文件: {ex.Message}", ex);
        }
    }

    private static void ApplyTimestampsBestEffort(string path, DateTime creationTimeUtc, DateTime lastWriteTimeUtc)
    {
        try
        {
            File.SetCreationTimeUtc(path, creationTimeUtc);
            File.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
        }
        catch
        {
            // Preserving timestamps is best-effort.
        }
    }

    private static bool IsPathInsideOrEqualDirectory(string path, string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullDirectory = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullPath.Length == 0 || fullDirectory.Length == 0)
            {
                return false;
            }

            return string.Equals(fullPath, fullDirectory, StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(
                       fullDirectory + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeExtension(string path)
    {
        string extension = Path.GetExtension(path);
        return string.IsNullOrEmpty(extension) ? string.Empty : extension.ToLowerInvariant();
    }

    private static string NormalizeAttribution(string? source)
    {
        if (!string.IsNullOrWhiteSpace(source) && KnownSources.Contains(source.Trim()))
        {
            return source.Trim();
        }

        return AttributionSources.Unclassified;
    }

    private void RaiseArchived(ScreenshotRecord record)
    {
        try
        {
            ScreenshotArchived?.Invoke(record);
        }
        catch
        {
            // Never let a subscriber break archiving.
        }
    }

    private void RaiseIndexChanged()
    {
        try
        {
            IndexChanged?.Invoke();
        }
        catch
        {
            // Never let a subscriber break index mutation.
        }
    }

    internal static bool IsPathInsideDirectory(string path, string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullDirectory = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullPath.Length == 0 || fullDirectory.Length == 0)
            {
                return false;
            }

            string directoryPrefix = fullDirectory + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDeleteFile(string path)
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
            // Ignore cleanup failures.
        }
    }
}
