using System.Collections.Concurrent;
using System.Globalization;
using GalgameManager.WinApp.Base.Contracts;
using PotatoVN.ScreenshotAlbum.Models;
using PotatoVN.ScreenshotAlbum.Storage;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Read-only historical screenshot scanner and batch archive executor. Matching is deliberately
/// conservative: exact play sessions first, then unambiguous daily playtime, then a manual choice.
/// </summary>
internal sealed class HistoryMatcherService
{
    private static readonly TimeSpan SessionEdgeTolerance = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClusterGap = TimeSpan.FromMinutes(30);
    private const int MaxShaCacheEntries = 4000;

    private readonly IPotatoVnApi _hostApi;
    private readonly AlbumStore _store;
    private readonly HostGameCatalog _catalog;
    private readonly ScreenshotArchiveService _archive;
    private readonly PlaySessionsReader _playSessionsReader;
    private readonly ConcurrentDictionary<(string Path, long Length, long LastWriteTicks), string> _shaCache = new();

    public HistoryMatcherService(
        IPotatoVnApi hostApi,
        AlbumStore store,
        HostGameCatalog catalog,
        ScreenshotArchiveService archive,
        PlaySessionsReader? playSessionsReader = null)
    {
        _hostApi = hostApi;
        _store = store;
        _catalog = catalog;
        _archive = archive;
        _playSessionsReader = playSessionsReader ?? new PlaySessionsReader();
    }

    public async Task<HistoryScanPlan> ScanAsync(
        AlbumSettings settings,
        CancellationToken ct,
        bool includeWindowsNative = false,
        bool playDaysOnly = true,
        IReadOnlyList<HostGameInfo>? preloadedGames = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        List<HostGameInfo> games = preloadedGames is { Count: > 0 }
            ? preloadedGames.ToList()
            : _catalog.Extract(_hostApi);

        return await Task.Run(
            async () => await ScanCoreAsync(
                settings,
                ct,
                includeWindowsNative,
                playDaysOnly,
                games).ConfigureAwait(false),
            ct).ConfigureAwait(false);
    }

    private async Task<HistoryScanPlan> ScanCoreAsync(
        AlbumSettings settings,
        CancellationToken ct,
        bool includeWindowsNative,
        bool playDaysOnly,
        List<HostGameInfo> games)
    {
        ct.ThrowIfCancellationRequested();

        var plan = new HistoryScanPlan();
        string? watchDirectory = null;
        try
        {
            watchDirectory = _store.ResolveWatchDirectory(settings);
        }
        catch
        {
        }

        plan.SourceDirectory = watchDirectory ?? string.Empty;

        bool isCustomPreset = string.Equals(
            settings.CapturePreset,
            CapturePresets.Custom,
            StringComparison.OrdinalIgnoreCase);
        string basePatterns = isCustomPreset ? settings.FileNamePatterns : AlbumSettings.DefaultFileNamePatterns;

        bool IsBaseMagpieMatch(string fileName) =>
            ScreenshotArchiveService.MatchesWildcardPatterns(fileName, basePatterns) ||
            (!isCustomPreset &&
             ScreenshotArchiveService.IsSupportedImageFileName(fileName) &&
             !ScreenshotArchiveService.IsKnownOtherToolScreenshot(fileName) &&
             ScreenshotArchiveService.TryMatchGameByFileName(fileName, games) is not null);

        var matchedFiles = new List<(string Path, bool IsBaseMatch)>();
        if (!string.IsNullOrWhiteSpace(watchDirectory) && Directory.Exists(watchDirectory))
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(watchDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(path);
                    bool isBaseMatch = IsBaseMagpieMatch(fileName);
                    if (isBaseMatch ||
                        (includeWindowsNative && ScreenshotArchiveService.IsSupportedImageFileName(fileName)))
                    {
                        matchedFiles.Add((path, isBaseMatch));
                    }
                }
            }
            catch
            {
            }
        }

        plan.TotalMatchedFiles = matchedFiles.Count;

        var indexBySha = new Dictionary<string, List<ScreenshotRecord>>(StringComparer.OrdinalIgnoreCase);
        var loadedIndex = _store.LoadIndex();
        if (loadedIndex is not null)
        {
            foreach (ScreenshotRecord record in loadedIndex)
            {
                if (record is not null && !string.IsNullOrWhiteSpace(record.Sha256Prefix))
                {
                    string key = record.Sha256Prefix.Trim();
                    if (!indexBySha.TryGetValue(key, out List<ScreenshotRecord>? bucket))
                    {
                        bucket = new List<ScreenshotRecord>();
                        indexBySha[key] = bucket;
                    }

                    bucket.Add(record);
                }
            }
        }

        List<PlaySessionInterval> sessions = await _playSessionsReader
            .ReadAsync(settings, ct)
            .ConfigureAwait(false);
        plan.LoadedPlaySessionsCount = sessions.Count;

        var ignoredOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (settings.IgnoredHistorySha256Prefixes is { Count: > 0 } ignoredPrefixes)
        {
            for (int i = 0; i < ignoredPrefixes.Count; i++)
            {
                string? rawKey = ignoredPrefixes[i];
                if (!string.IsNullOrWhiteSpace(rawKey))
                {
                    ignoredOrder[rawKey.Trim()] = i;
                }
            }
        }

        var matcherItems = new List<HistoryScreenshotItem>();
        foreach ((string path, bool isBaseMatch) in matchedFiles)
        {
            ct.ThrowIfCancellationRequested();

            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists)
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            string fullSha256;
            try
            {
                fullSha256 = await GetOrComputeFullSha256Async(path, info, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            string sha256Prefix = fullSha256.Length <= 16 ? fullSha256 : fullSha256[..16];
            string fileName = Path.GetFileName(path);
            bool isWindowsNative = includeWindowsNative && !isBaseMatch;
            var item = new HistoryScreenshotItem
            {
                SourcePath = path,
                FileName = fileName,
                FileSize = info.Length,
                CapturedAt = ScreenshotArchiveService.ResolveCapturedAt(info),
                Sha256Prefix = sha256Prefix,
                IsWindowsNative = isWindowsNative,
                SelectedForArchive = true
            };

            ScreenshotRecord? indexedRecord = null;
            bool isVerifiedDuplicate = false;
            if (!string.IsNullOrWhiteSpace(sha256Prefix) &&
                !ScreenshotArchiveService.IsPathInsideDirectory(path, settings.ArchiveRoot) &&
                indexBySha.TryGetValue(sha256Prefix, out List<ScreenshotRecord>? matchingRecords))
            {
                foreach (ScreenshotRecord candidate in matchingRecords)
                {
                    if (await VerifyArchivedDuplicateAsync(
                        path,
                        info.Length,
                        settings.ArchiveRoot,
                        candidate.RelativePath,
                        fullSha256,
                        ct).ConfigureAwait(false))
                    {
                        indexedRecord = candidate;
                        isVerifiedDuplicate = true;
                        break;
                    }
                }
            }
            if (isVerifiedDuplicate && indexedRecord is not null)
            {
                item.AlreadyIndexed = true;
                plan.AlreadyIndexedCount++;
                item.SelectedForArchive = false;
                plan.DuplicateItems.Add(new HistoryDuplicateItem
                {
                    SourcePath = path,
                    FileName = fileName,
                    FileSize = info.Length,
                    CapturedAt = item.CapturedAt,
                    MatchedRelativePath = indexedRecord.RelativePath ?? string.Empty,
                    MatchedOriginalFileName = !string.IsNullOrWhiteSpace(indexedRecord.OriginalFileName)
                        ? indexedRecord.OriginalFileName
                        : Path.GetFileName(indexedRecord.RelativePath ?? string.Empty)
                });
                continue;
            }

            if (ignoredOrder.Count > 0 && ignoredOrder.ContainsKey(sha256Prefix))
            {
                item.SelectedForArchive = false;
                plan.IgnoredCount++;
                plan.IgnoredItems.Add(item);
                continue;
            }

            MatchItem(item, games, sessions);
            if (item.IsWindowsNative && playDaysOnly && item.Confidence == MatchConfidence.Unmatched)
            {
                continue;
            }

            if (item.IsWindowsNative && item.Confidence == MatchConfidence.Unmatched)
            {
                item.SelectedForArchive = false;
            }

            CountConfidence(plan, item.Confidence);
            matcherItems.Add(item);
        }

        if (loadedIndex is not null)
        {
            foreach (ScreenshotRecord record in loadedIndex)
            {
                ct.ThrowIfCancellationRequested();
                if (record is null ||
                    (!string.IsNullOrWhiteSpace(record.GameUuid) &&
                     Guid.TryParse(record.GameUuid, out Guid parsedGuid) &&
                     parsedGuid != Guid.Empty))
                {
                    continue;
                }

                string? archivedFullPath = ScreenshotArchiveService.ResolveArchiveFilePath(
                    settings.ArchiveRoot,
                    record.RelativePath);
                if (string.IsNullOrWhiteSpace(archivedFullPath))
                {
                    continue;
                }

                FileInfo fileInfo;
                try
                {
                    fileInfo = new FileInfo(archivedFullPath);
                    if (!fileInfo.Exists)
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                var item = new HistoryScreenshotItem
                {
                    IsArchivedUnclassified = true,
                    ExistingRecordId = record.Id,
                    SourcePath = archivedFullPath,
                    FileName = !string.IsNullOrWhiteSpace(record.OriginalFileName)
                        ? record.OriginalFileName
                        : Path.GetFileName(archivedFullPath),
                    FileSize = fileInfo.Length,
                    CapturedAt = record.CapturedAt != default
                        ? record.CapturedAt
                        : ScreenshotArchiveService.ResolveCapturedAt(fileInfo),
                    Sha256Prefix = record.Sha256Prefix ?? string.Empty,
                    SelectedForArchive = false
                };

                MatchItem(item, games, sessions);
                item.SelectedForArchive = item.SuggestedGameUuid is not null;
                plan.UnclassifiedArchivedCount++;
                CountConfidence(plan, item.Confidence);
                matcherItems.Add(item);
            }
        }

        plan.IgnoredItems = plan.IgnoredItems
            .OrderByDescending(item =>
                !string.IsNullOrWhiteSpace(item.Sha256Prefix) &&
                ignoredOrder.TryGetValue(item.Sha256Prefix.Trim(), out int order)
                    ? order
                    : -1)
            .ThenByDescending(static item => item.CapturedAt)
            .ToList();

        Dictionary<DateOnly, List<HistoryCandidate>> dayCandidates = BuildDayCandidates(matcherItems, games);
        plan.Clusters = BuildClusters(matcherItems, dayCandidates);
        return plan;
    }

    public async Task<(int Deleted, int Failed, List<string> Errors)> DeleteDuplicateSourceFilesAsync(
        IEnumerable<HistoryDuplicateItem> duplicates,
        AlbumSettings settings,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(duplicates);
        ArgumentNullException.ThrowIfNull(settings);

        int deleted = 0;
        int failed = 0;
        var errors = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (HistoryDuplicateItem? duplicate in duplicates)
        {
            ct.ThrowIfCancellationRequested();
            if (duplicate is null || string.IsNullOrWhiteSpace(duplicate.SourcePath))
            {
                continue;
            }

            string sourcePath = duplicate.SourcePath.Trim();
            if (!seenPaths.Add(sourcePath))
            {
                continue;
            }

            string fileName = string.IsNullOrWhiteSpace(duplicate.FileName)
                ? Path.GetFileName(sourcePath)
                : duplicate.FileName;
            try
            {
                string fullPath = Path.GetFullPath(sourcePath);
                string archiveRoot = settings.ArchiveRoot?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(archiveRoot))
                {
                    failed++;
                    errors.Add($"{fileName}: 未配置归档目录，已跳过");
                    continue;
                }

                if (ScreenshotArchiveService.IsPathInsideDirectory(fullPath, archiveRoot))
                {
                    failed++;
                    errors.Add($"{fileName}: 源文件位于归档目录内，已跳过");
                    continue;
                }

                if (!File.Exists(fullPath))
                {
                    failed++;
                    errors.Add($"{fileName}: 源文件不存在");
                    continue;
                }

                string? archivedPath = ScreenshotArchiveService.ResolveArchiveFilePath(
                    archiveRoot,
                    duplicate.MatchedRelativePath);
                if (string.IsNullOrWhiteSpace(archivedPath))
                {
                    failed++;
                    errors.Add($"{fileName}: 归档副本相对路径无效，已跳过");
                    continue;
                }

                if (!File.Exists(archivedPath))
                {
                    failed++;
                    errors.Add($"{fileName}: 归档副本不存在，已跳过");
                    continue;
                }

                var sourceInfo = new FileInfo(fullPath);
                var archivedInfo = new FileInfo(archivedPath);
                if (sourceInfo.Length != archivedInfo.Length)
                {
                    failed++;
                    errors.Add($"{fileName}: 原图与归档副本大小不一致，已跳过");
                    continue;
                }

                string sourceSha = await ScreenshotArchiveService
                    .ComputeSha256HexAsync(fullPath, ct)
                    .ConfigureAwait(false);
                string archivedSha = await ScreenshotArchiveService
                    .ComputeSha256HexAsync(archivedPath, ct)
                    .ConfigureAwait(false);
                if (!IsFullSha256(sourceSha) ||
                    !IsFullSha256(archivedSha) ||
                    !string.Equals(sourceSha, archivedSha, StringComparison.OrdinalIgnoreCase))
                {
                    failed++;
                    errors.Add($"{fileName}: 全量 SHA-256 不一致，已跳过");
                    continue;
                }

                File.Delete(fullPath);
                deleted++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                errors.Add($"{fileName}: {ex.Message}");
            }
        }

        return (deleted, failed, errors);
    }

    private async Task<bool> VerifyArchivedDuplicateAsync(
        string sourcePath,
        long sourceLength,
        string? archiveRoot,
        string? matchedRelativePath,
        string sourceFullSha256,
        CancellationToken ct)
    {
        if (!IsFullSha256(sourceFullSha256))
        {
            return false;
        }

        string? archivedPath = ScreenshotArchiveService.ResolveArchiveFilePath(archiveRoot, matchedRelativePath);
        if (string.IsNullOrWhiteSpace(archivedPath) || !File.Exists(archivedPath))
        {
            return false;
        }

        try
        {
            var archivedInfo = new FileInfo(archivedPath);
            if (!archivedInfo.Exists || archivedInfo.Length != sourceLength)
            {
                return false;
            }

            string archivedSha256 = await GetOrComputeFullSha256Async(archivedPath, archivedInfo, ct)
                .ConfigureAwait(false);
            return IsFullSha256(archivedSha256) &&
                   string.Equals(sourceFullSha256, archivedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> GetOrComputeFullSha256Async(
        string path,
        FileInfo info,
        CancellationToken ct)
    {
        var cacheKey = (Path: path, Length: info.Length, LastWriteTicks: info.LastWriteTimeUtc.Ticks);
        if (_shaCache.TryGetValue(cacheKey, out string? cachedSha256) &&
            cachedSha256 is not null &&
            IsFullSha256(cachedSha256))
        {
            return cachedSha256;
        }

        string fullSha256 = await Task.Run(
            () => ScreenshotArchiveService.ComputeSha256HexAsync(path, ct),
            ct).ConfigureAwait(false);
        if (IsFullSha256(fullSha256))
        {
            if (_shaCache.Count > MaxShaCacheEntries)
            {
                _shaCache.Clear();
            }

            _shaCache[cacheKey] = fullSha256;
        }

        return fullSha256;
    }

    private static bool IsFullSha256(string? value) =>
        value is { Length: 64 } && value.All(static character => Uri.IsHexDigit(character));

    public async Task<BatchArchiveResult> ExecutePlanAsync(
        IEnumerable<HistoryScreenshotItem> items,
        AlbumSettings settings,
        IProgress<BatchArchiveProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(settings);

        List<HistoryScreenshotItem> selectedItems = items
            .Where(static item => item is not null && item.SelectedForArchive && !item.AlreadyIndexed)
            .ToList();

        var result = new BatchArchiveResult
        {
            TotalRequested = selectedItems.Count
        };
        if (selectedItems.Count == 0)
        {
            return result;
        }

        List<HostGameInfo> games = _catalog.Extract(_hostApi);
        int processed = 0;
        foreach (HistoryScreenshotItem item in selectedItems)
        {
            ct.ThrowIfCancellationRequested();

            HostGameInfo? game = item.SelectedGameUuid is { } selectedUuid && selectedUuid != Guid.Empty
                ? FindGame(games, selectedUuid)
                : null;

            string attributionSource;
            if (item.SelectedGameUuid != item.SuggestedGameUuid)
            {
                attributionSource = AttributionSources.Manual;
            }
            else if (item.SelectedGameUuid is null)
            {
                attributionSource = AttributionSources.Unclassified;
            }
            else
            {
                attributionSource = item.AttributionSource;
            }

            ScreenshotRecord? record = null;
            bool counted = false;
            try
            {
                if (item.IsArchivedUnclassified && !string.IsNullOrWhiteSpace(item.ExistingRecordId))
                {
                    if (game is null)
                    {
                        result.Skipped++;
                        counted = true;
                    }
                    else
                    {
                        (bool reassigned, string? reassignError) = await _archive
                            .ReassignRecordAsync(item.ExistingRecordId, game, settings)
                            .ConfigureAwait(false);
                        if (reassigned)
                        {
                            result.Succeeded++;
                        }
                        else
                        {
                            result.Failed++;
                            result.Errors.Add($"{item.FileName}: {reassignError ?? "重新归类失败"}");
                        }

                        counted = true;
                    }
                }
                else if (ScreenshotArchiveService.IsPathInsideDirectory(item.SourcePath, settings.ArchiveRoot))
                {
                    result.Skipped++;
                    result.Errors.Add($"{item.FileName}: 源文件位于归档目录内，已跳过");
                    counted = true;
                }
                else
                {
                    record = await _archive.ArchiveFileAsync(
                        item.SourcePath,
                        game,
                        attributionSource,
                        settings,
                        ct,
                        isBatchHistorical: true).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed++;
                result.Errors.Add($"{item.FileName}: {ex.Message}");
                counted = true;
            }

            if (record is not null)
            {
                result.Succeeded++;
            }
            else if (!counted)
            {
                if (_archive.HasLiveArchivedSha256(item.Sha256Prefix, settings.ArchiveRoot))
                {
                    result.Skipped++;
                }
                else
                {
                    result.Failed++;
                    result.Errors.Add($"{item.FileName}: 文件未就绪或归档未完成");
                }
            }

            processed++;
            progress?.Report(new BatchArchiveProgress
            {
                Processed = processed,
                Total = selectedItems.Count,
                Succeeded = result.Succeeded,
                Skipped = result.Skipped,
                Failed = result.Failed,
                CurrentFileName = item.FileName
            });
        }

        return result;
    }

    private static void MatchItem(
        HistoryScreenshotItem item,
        IReadOnlyList<HostGameInfo> games,
        IReadOnlyList<PlaySessionInterval> sessions)
    {
        PlaySessionInterval? session = FindBestSession(item.CapturedAt, games, sessions);
        if (session is not null)
        {
            HostGameInfo? sessionGame = FindGame(games, session.GameUuid);
            if (sessionGame is not null)
            {
                item.Confidence = MatchConfidence.Exact;
                item.SuggestedGameUuid = sessionGame.Uuid;
                item.SuggestedGameName = sessionGame.DisplayName;
                item.SelectedGameUuid = sessionGame.Uuid;
                item.MatchReason = FormatSessionReason(session);
                item.AttributionSource = AttributionSources.PlaySessionsHistory;
                item.Candidates = new List<HistoryCandidate>();
                return;
            }
        }

        if (ScreenshotArchiveService.TryMatchGameByFileName(item.FileName, games) is { } fileMatchedGame)
        {
            item.Confidence = MatchConfidence.High;
            item.SuggestedGameUuid = fileMatchedGame.Uuid;
            item.SuggestedGameName = fileMatchedGame.DisplayName;
            item.SelectedGameUuid = fileMatchedGame.Uuid;
            item.MatchReason = $"按 Magpie 截图文件名匹配：{fileMatchedGame.DisplayName}";
            item.AttributionSource = AttributionSources.FileNameMatch;
            item.Candidates = new List<HistoryCandidate>();
            return;
        }

        DateOnly capturedDate = DateOnly.FromDateTime(item.CapturedAt.LocalDateTime);
        List<DailyGameCandidate> dailyCandidates = games
            .Where(static game => game.Uuid != Guid.Empty)
            .Select(game => new DailyGameCandidate(
                game,
                game.DailyPlayedMinutes.GetValueOrDefault(capturedDate)))
            .Where(static candidate => candidate.Minutes > 0)
            .OrderByDescending(static candidate => candidate.Minutes)
            .ThenBy(static candidate => candidate.Game.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dailyCandidates.Count == 1)
        {
            DailyGameCandidate match = dailyCandidates[0];
            item.Confidence = MatchConfidence.High;
            item.SuggestedGameUuid = match.Game.Uuid;
            item.SuggestedGameName = match.Game.DisplayName;
            item.SelectedGameUuid = match.Game.Uuid;
            item.MatchReason = $"当日仅游玩此作（{match.Minutes} 分钟）";
            item.AttributionSource = AttributionSources.DailyPlayTimeHistory;
            item.Candidates = new List<HistoryCandidate>();
            return;
        }

        if (dailyCandidates.Count >= 2)
        {
            item.Confidence = MatchConfidence.MultiCandidate;
            item.SuggestedGameUuid = null;
            item.SuggestedGameName = null;
            item.SelectedGameUuid = null;
            item.MatchReason = $"当日游玩了 {dailyCandidates.Count} 款作品，请确认";
            item.AttributionSource = AttributionSources.Unclassified;
            item.Candidates = dailyCandidates
                .Select(static candidate => new HistoryCandidate
                {
                    GameUuid = candidate.Game.Uuid,
                    DisplayName = candidate.Game.DisplayName,
                    DailyMinutes = candidate.Minutes,
                    Reason = $"当日游玩 {candidate.Minutes} 分钟"
                })
                .ToList();
            return;
        }

        item.Confidence = MatchConfidence.Unmatched;
        item.SuggestedGameUuid = null;
        item.SuggestedGameName = null;
        item.SelectedGameUuid = null;
        item.MatchReason = "当日无游玩记录";
        item.AttributionSource = AttributionSources.Unclassified;
        item.Candidates = new List<HistoryCandidate>();
    }

    private static PlaySessionInterval? FindBestSession(
        DateTimeOffset capturedAt,
        IReadOnlyList<HostGameInfo> games,
        IReadOnlyList<PlaySessionInterval> sessions)
    {
        PlaySessionInterval? best = null;
        bool bestStrictlyContains = false;
        long bestMidpointDistance = long.MaxValue;

        foreach (PlaySessionInterval session in sessions)
        {
            if (session.GameUuid == Guid.Empty ||
                FindGame(games, session.GameUuid) is null ||
                capturedAt < session.Start - SessionEdgeTolerance ||
                capturedAt > session.End + SessionEdgeTolerance)
            {
                continue;
            }

            bool strictlyContains = capturedAt >= session.Start && capturedAt <= session.End;
            DateTimeOffset midpoint = session.Start + ((session.End - session.Start) / 2);
            long midpointDistance = Math.Abs((midpoint - capturedAt).Ticks);

            if (best is null ||
                (strictlyContains && !bestStrictlyContains) ||
                (strictlyContains == bestStrictlyContains && midpointDistance < bestMidpointDistance) ||
                (strictlyContains == bestStrictlyContains &&
                 midpointDistance == bestMidpointDistance &&
                 session.Start > best.Start))
            {
                best = session;
                bestStrictlyContains = strictlyContains;
                bestMidpointDistance = midpointDistance;
            }
        }

        return best;
    }

    private static string FormatSessionReason(PlaySessionInterval session)
    {
        DateTimeOffset start = session.Start.ToLocalTime();
        DateTimeOffset end = session.End.ToLocalTime();
        return $"命中游玩时段 {start.ToString("HH:mm", CultureInfo.InvariantCulture)}–" +
               end.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private static HistoryCluster BuildCluster(
        IReadOnlyList<HistoryScreenshotItem> items,
        IReadOnlyDictionary<DateOnly, List<HistoryCandidate>> dayCandidates)
    {
        HistoryScreenshotItem first = items[0];
        HistoryScreenshotItem last = items[items.Count - 1];
        DateOnly date = DateOnly.FromDateTime(first.CapturedAt.LocalDateTime);

        Guid? suggestedUuid = ResolveClusterSuggestedGame(items, out string? suggestedName);
        MatchConfidence confidence = ResolveClusterConfidence(items);
        List<HistoryCandidate> candidates = dayCandidates.TryGetValue(date, out List<HistoryCandidate>? dayList)
            ? dayList
            : new List<HistoryCandidate>();

        return new HistoryCluster
        {
            ClusterId = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "_" +
                        first.CapturedAt.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture),
            Date = date,
            StartTime = first.CapturedAt,
            EndTime = last.CapturedAt,
            OverallConfidence = confidence,
            SuggestedGameUuid = suggestedUuid,
            SuggestedGameName = suggestedName,
            SummaryReason = BuildClusterSummary(items, confidence, suggestedName),
            IsArchivedUnclassified = first.IsArchivedUnclassified,
            DayCandidates = candidates,
            Items = items.ToList()
        };
    }

    private static List<HistoryCluster> BuildClusters(
        IReadOnlyList<HistoryScreenshotItem> items,
        IReadOnlyDictionary<DateOnly, List<HistoryCandidate>> dayCandidates)
    {
        var clusters = new List<HistoryCluster>();
        if (items.Count == 0)
        {
            return clusters;
        }

        List<HistoryScreenshotItem> ordered = items
            .OrderBy(static item => item.CapturedAt)
            .ToList();

        var current = new List<HistoryScreenshotItem> { ordered[0] };
        for (int index = 1; index < ordered.Count; index++)
        {
            HistoryScreenshotItem previous = ordered[index - 1];
            HistoryScreenshotItem item = ordered[index];
            bool split = DateOnly.FromDateTime(previous.CapturedAt.LocalDateTime) !=
                         DateOnly.FromDateTime(item.CapturedAt.LocalDateTime) ||
                         item.CapturedAt - previous.CapturedAt > ClusterGap ||
                         previous.IsArchivedUnclassified != item.IsArchivedUnclassified ||
                         HasConflictingStrongSuggestions(previous, item);

            if (split)
            {
                clusters.Add(BuildCluster(current, dayCandidates));
                current = new List<HistoryScreenshotItem>();
            }

            current.Add(item);
        }

        clusters.Add(BuildCluster(current, dayCandidates));
        return clusters
            .OrderByDescending(static cluster => cluster.EndTime)
            .ToList();
    }

    private static bool HasConflictingStrongSuggestions(
        HistoryScreenshotItem previous,
        HistoryScreenshotItem current)
    {
        return IsStrongSuggestion(previous) &&
               IsStrongSuggestion(current) &&
               previous.SuggestedGameUuid != current.SuggestedGameUuid;
    }

    private static bool IsStrongSuggestion(HistoryScreenshotItem item)
        => item.Confidence is MatchConfidence.Exact or MatchConfidence.High &&
           item.SuggestedGameUuid is not null;

    private static MatchConfidence ResolveClusterConfidence(IReadOnlyList<HistoryScreenshotItem> items)
    {
        if (items.All(static item => item.Confidence == MatchConfidence.Exact))
        {
            return MatchConfidence.Exact;
        }

        if (items.All(static item => item.Confidence is MatchConfidence.Exact or MatchConfidence.High))
        {
            return MatchConfidence.High;
        }

        if (items.Any(static item => item.Confidence == MatchConfidence.MultiCandidate))
        {
            return MatchConfidence.MultiCandidate;
        }

        return MatchConfidence.Unmatched;
    }

    private static Guid? ResolveClusterSuggestedGame(
        IReadOnlyList<HistoryScreenshotItem> items,
        out string? suggestedName)
    {
        suggestedName = null;
        Guid? firstUuid = items[0].SuggestedGameUuid;
        if (firstUuid is null)
        {
            return null;
        }

        foreach (HistoryScreenshotItem item in items)
        {
            if (item.SuggestedGameUuid != firstUuid)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(suggestedName))
            {
                suggestedName = item.SuggestedGameName;
            }
        }

        return firstUuid;
    }

    private static string BuildClusterSummary(
        IReadOnlyList<HistoryScreenshotItem> items,
        MatchConfidence confidence,
        string? suggestedName)
    {
        string firstReason = items[0].MatchReason;
        if (items.All(item => string.Equals(item.MatchReason, firstReason, StringComparison.Ordinal)))
        {
            return firstReason;
        }

        return confidence switch
        {
            MatchConfidence.Exact when !string.IsNullOrWhiteSpace(suggestedName) =>
                $"命中 {suggestedName} 的游玩时段（{items.Count} 张）",
            MatchConfidence.Exact => $"命中游玩时段（{items.Count} 张）",
            MatchConfidence.High => firstReason,
            MatchConfidence.MultiCandidate => firstReason,
            _ => firstReason
        };
    }

    private static Dictionary<DateOnly, List<HistoryCandidate>> BuildDayCandidates(
        IReadOnlyList<HistoryScreenshotItem> items,
        IReadOnlyList<HostGameInfo> games)
    {
        var byDate = new Dictionary<DateOnly, List<HistoryCandidate>>();
        var dates = new HashSet<DateOnly>();
        foreach (HistoryScreenshotItem item in items)
        {
            DateOnly date = DateOnly.FromDateTime(item.CapturedAt.LocalDateTime);
            dates.Add(date);
        }

        foreach (DateOnly date in dates)
        {
            List<HistoryCandidate> dayList = games
                .Where(static game => game.Uuid != Guid.Empty)
                .Select(game => new DailyGameCandidate(
                    game,
                    game.DailyPlayedMinutes.GetValueOrDefault(date)))
                .Where(static candidate => candidate.Minutes > 0)
                .OrderByDescending(static candidate => candidate.Minutes)
                .ThenBy(static candidate => candidate.Game.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(static candidate => new HistoryCandidate
                {
                    GameUuid = candidate.Game.Uuid,
                    DisplayName = candidate.Game.DisplayName,
                    DailyMinutes = candidate.Minutes,
                    Reason = $"当日游玩 {candidate.Minutes} 分钟"
                })
                .ToList();
            if (dayList.Count > 0)
            {
                byDate[date] = dayList;
            }
        }

        return byDate;
    }

    private static HostGameInfo? FindGame(IReadOnlyList<HostGameInfo> games, Guid uuid)
    {
        if (uuid == Guid.Empty)
        {
            return null;
        }

        foreach (HostGameInfo game in games)
        {
            if (game.Uuid == uuid)
            {
                return game;
            }
        }

        return null;
    }

    private static void CountConfidence(HistoryScanPlan plan, MatchConfidence confidence)
    {
        switch (confidence)
        {
            case MatchConfidence.Exact:
                plan.ExactCount++;
                break;
            case MatchConfidence.High:
                plan.HighCount++;
                break;
            case MatchConfidence.MultiCandidate:
                plan.MultiCandidateCount++;
                break;
            default:
                plan.UnmatchedCount++;
                break;
        }
    }

    private sealed record DailyGameCandidate(HostGameInfo Game, int Minutes);
}
