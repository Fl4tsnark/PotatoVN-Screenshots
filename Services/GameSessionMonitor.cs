using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using GalgameManager.Models;
using GalgameManager.Models.BgTasks;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Models.Msgs;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.ScreenshotAlbum.Models;

namespace PotatoVN.ScreenshotAlbum.Services;

/// <summary>
/// Determines which PotatoVN game is currently on screen so freshly captured screenshots can be
/// attributed. Uses a layered strategy: live messenger sessions, host tray play-time tasks,
/// a post-exit grace window, and finally a P/Invoke process matcher that works across integrity
/// levels (e.g. elevated games).
/// </summary>
internal sealed class GameSessionMonitor
{
    private const int ProcessQueryLimitedInformation = 0x1000;

    private static readonly TimeSpan TaskGracePeriod = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecentRetention = TimeSpan.FromMinutes(5);

    private readonly IPotatoVnApi _hostApi;
    private readonly Action<InfoBarSeverity, string> _log;
    private readonly object _messengerToken = new();
    private readonly object _stateLock = new();

    private readonly Dictionary<Guid, ActiveGameEntry> _active = new();
    private readonly Dictionary<Guid, RecentlyStoppedGame> _recentlyStopped = new();

    private volatile bool _disposed;

    public GameSessionMonitor(IPotatoVnApi hostApi, Action<InfoBarSeverity, string> log)
    {
        _hostApi = hostApi;
        _log = log;
    }

    public void Start()
    {
        try
        {
            _hostApi.Messenger?.Register<GalgamePlayedMessage>(
                _messengerToken,
                (_, msg) => OnGamePlayed(msg.Value));

            _hostApi.Messenger?.Register<GalgameStoppedMessage>(
                _messengerToken,
                (_, msg) => OnGameStopped(msg.Value));
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"注册游玩消息监听失败: {ex.Message}");
        }
    }

    public void Stop()
    {
        _disposed = true;

        try
        {
            _hostApi.Messenger?.UnregisterAll(_messengerToken);
        }
        catch
        {
            // Ignore messenger unregister errors during uninstall.
        }

        lock (_stateLock)
        {
            _active.Clear();
            _recentlyStopped.Clear();
        }
    }

    public (HostGameInfo? Game, string AttributionSource) ResolveCurrentGame(
        AlbumSettings settings,
        IReadOnlyList<HostGameInfo> games)
    {
        games ??= Array.Empty<HostGameInfo>();
        int graceSeconds = settings?.PostExitGraceSeconds ?? 20;
        DateTimeOffset now = DateTimeOffset.Now;

        ActiveGameEntry[] activeSnapshot;
        RecentlyStoppedGame[] recentSnapshot;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return (null, AttributionSources.Unclassified);
            }

            PruneRecentLocked(now);
            activeSnapshot = _active.Values.ToArray();
            recentSnapshot = _recentlyStopped.Values.ToArray();
        }

        // Step 1: an active Messenger session (verify it is still running when ambiguous or stale).
        if (activeSnapshot.Length > 0)
        {
            ActiveGameEntry[] ordered = activeSnapshot
                .OrderByDescending(static entry => entry.StartedAt)
                .ToArray();
            ActiveGameEntry best = ordered[0];
            HostGameInfo? bestGame = FindGame(games, best.GameUuid);
            bool withinGrace = (now - best.StartedAt) < TaskGracePeriod;

            if (ordered.Length == 1 && withinGrace)
            {
                return (bestGame, AttributionSources.LiveSession);
            }

            List<BgTaskBase>? bgTasks = SafeGetBgTasks();
            if (bgTasks is null)
            {
                // Cannot verify; trust the Messenger signal.
                return (bestGame, AttributionSources.LiveSession);
            }

            foreach (ActiveGameEntry entry in ordered)
            {
                HostGameInfo? candidate = FindGame(games, entry.GameUuid);
                string? name = candidate?.DisplayName ?? entry.GameName;
                if (IsGamePlayTimeTaskRunning(bgTasks, entry.GameUuid, name))
                {
                    return (candidate, AttributionSources.LiveSession);
                }
            }

            // Active but no running task — treat as stale and fall through.
        }

        // Step 2: host tray play-time tasks vs catalog (handles plugin loaded mid-game).
        List<BgTaskBase>? trayTasks = SafeGetBgTasks();
        if (trayTasks is not null && games.Count > 0)
        {
            HostGameInfo? matched = MatchGameByActiveTrayTask(trayTasks, games);
            if (matched is not null)
            {
                return (matched, AttributionSources.LiveSession);
            }
        }

        // Step 3: a game that stopped within the post-exit grace window.
        if (recentSnapshot.Length > 0)
        {
            RecentlyStoppedGame recent = recentSnapshot
                .OrderByDescending(static entry => entry.StoppedAt)
                .First();
            if ((now - recent.StoppedAt).TotalSeconds <= graceSeconds)
            {
                HostGameInfo? stoppedGame = FindGame(games, recent.GameUuid);
                if (stoppedGame is not null)
                {
                    return (stoppedGame, AttributionSources.LiveSession);
                }
            }
        }

        // Step 4: process matcher fallback.
        HostGameInfo? processGame = TryMatchByProcess(games);
        if (processGame is not null)
        {
            return (processGame, AttributionSources.ProcessMatch);
        }

        return (null, AttributionSources.Unclassified);
    }

    private void OnGamePlayed(Galgame? game)
    {
        if (_disposed || game is null || game.Uuid == Guid.Empty)
        {
            return;
        }

        string? name = ReadGameName(game);
        DateTimeOffset now = DateTimeOffset.Now;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _active[game.Uuid] = new ActiveGameEntry
            {
                GameUuid = game.Uuid,
                GameName = name,
                StartedAt = now
            };
            _recentlyStopped.Remove(game.Uuid);
        }
    }

    private void OnGameStopped(Galgame? game)
    {
        if (_disposed || game is null || game.Uuid == Guid.Empty)
        {
            return;
        }

        string? name = ReadGameName(game);
        DateTimeOffset now = DateTimeOffset.Now;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(name) && _active.TryGetValue(game.Uuid, out ActiveGameEntry? activeEntry))
            {
                name = activeEntry.GameName;
            }

            _active.Remove(game.Uuid);
            _recentlyStopped[game.Uuid] = new RecentlyStoppedGame
            {
                GameUuid = game.Uuid,
                GameName = name,
                StoppedAt = now
            };
            PruneRecentLocked(now);
        }
    }

    private void PruneRecentLocked(DateTimeOffset now)
    {
        if (_recentlyStopped.Count == 0)
        {
            return;
        }

        List<Guid>? expired = null;
        foreach (KeyValuePair<Guid, RecentlyStoppedGame> pair in _recentlyStopped)
        {
            if (now - pair.Value.StoppedAt > RecentRetention)
            {
                (expired ??= new List<Guid>()).Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (Guid id in expired)
            {
                _recentlyStopped.Remove(id);
            }
        }
    }

    private List<BgTaskBase>? SafeGetBgTasks()
    {
        try
        {
            return _hostApi.GetBgTasks()?.ToList();
        }
        catch
        {
            return null;
        }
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

    private static string? ReadGameName(Galgame game)
    {
        try
        {
            string? name = game.Name?.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }
        catch
        {
            // Ignore property access failure.
        }

        try
        {
            string? cn = game.ChineseName?.Value;
            if (!string.IsNullOrWhiteSpace(cn))
            {
                return cn.Trim();
            }
        }
        catch
        {
            // Ignore property access failure.
        }

        return null;
    }

    private static bool IsActiveTrayTask(BgTaskBase task)
    {
        try
        {
            if (!task.ProgressOnTrayIcon)
            {
                return false;
            }

            return task.IsRunning || (task.Task is not null && !task.Task.IsCompleted);
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetProgressMessage(BgTaskBase task)
    {
        try
        {
            return task.CurrentProgress?.Message;
        }
        catch
        {
            return null;
        }
    }

    private static HostGameInfo? MatchGameByActiveTrayTask(
        IEnumerable<BgTaskBase> tasks,
        IReadOnlyList<HostGameInfo> games)
    {
        List<BgTaskBase> activeTrayTasks = new();
        foreach (BgTaskBase task in tasks)
        {
            if (IsActiveTrayTask(task))
            {
                activeTrayTasks.Add(task);
            }
        }

        if (activeTrayTasks.Count == 0)
        {
            return null;
        }

        // Tier 1: UUID-based OnSearch match (PotatoVN builds that override OnSearch).
        foreach (HostGameInfo game in games)
        {
            if (game.Uuid == Guid.Empty)
            {
                continue;
            }

            string uuid = game.Uuid.ToString("D");
            foreach (BgTaskBase task in activeTrayTasks)
            {
                try
                {
                    if (task.OnSearch(uuid) && !task.OnSearch("__probe__"))
                    {
                        return game;
                    }
                }
                catch
                {
                    // Ignore defective third-party BgTask implementations.
                }
            }
        }

        // Tier 2: match the game display name embedded in the task progress message.
        foreach (BgTaskBase task in activeTrayTasks)
        {
            string? message = TryGetProgressMessage(task);
            if (string.IsNullOrWhiteSpace(message))
            {
                continue;
            }

            HostGameInfo? match = null;
            int count = 0;
            foreach (HostGameInfo game in games)
            {
                if (!string.IsNullOrWhiteSpace(game.DisplayName) &&
                    message.Contains(game.DisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    match = game;
                    count++;
                    if (count > 1)
                    {
                        break;
                    }
                }
            }

            if (count == 1)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// Zero-reflection detection of PotatoVN's RecordPlayTimeTask (unique <c>ProgressOnTrayIcon == true</c>).
    /// </summary>
    private static bool IsGamePlayTimeTaskRunning(
        IEnumerable<BgTaskBase>? tasks,
        Guid gameUuid,
        string? gameName)
    {
        if (tasks is null || gameUuid == Guid.Empty)
        {
            return false;
        }

        string uuid = gameUuid.ToString("D");
        List<BgTaskBase>? activeTrayTasks = null;

        foreach (BgTaskBase task in tasks)
        {
            if (!IsActiveTrayTask(task))
            {
                continue;
            }

            activeTrayTasks ??= new List<BgTaskBase>();
            activeTrayTasks.Add(task);

            try
            {
                if (task.OnSearch(uuid) && !task.OnSearch("__probe__"))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore defective third-party BgTask implementations.
            }
        }

        if (activeTrayTasks is null || activeTrayTasks.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(gameName))
        {
            foreach (BgTaskBase task in activeTrayTasks)
            {
                string? message = TryGetProgressMessage(task);
                if (!string.IsNullOrWhiteSpace(message) &&
                    message.Contains(gameName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        foreach (BgTaskBase task in activeTrayTasks)
        {
            if (string.IsNullOrWhiteSpace(TryGetProgressMessage(task)))
            {
                return true;
            }
        }

        return false;
    }

    private HostGameInfo? TryMatchByProcess(IReadOnlyList<HostGameInfo> games)
    {
        if (games.Count == 0)
        {
            return null;
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return null;
        }

        var snapshots = new List<ProcessSnapshot>();
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    string processName = process.ProcessName;
                    if (string.IsNullOrWhiteSpace(processName))
                    {
                        continue;
                    }

                    snapshots.Add(new ProcessSnapshot
                    {
                        ProcessName = processName.Trim(),
                        ImagePath = TryGetProcessImagePath(process.Id)
                    });
                }
                catch
                {
                    // Skip processes that exit or deny access while enumerating.
                }
            }
        }
        finally
        {
            foreach (Process process in processes)
            {
                try
                {
                    process.Dispose();
                }
                catch
                {
                    // Ignore dispose errors.
                }
            }
        }

        // Pass 1a: exact executable path matches always take precedence, regardless of
        // which process happens to be enumerated first.
        foreach (ProcessSnapshot process in snapshots)
        {
            string? imagePath = NormalizePath(process.ImagePath);
            if (imagePath is null)
            {
                continue;
            }

            foreach (HostGameInfo game in games)
            {
                string? exePath = NormalizePath(game.ExePath);
                if (exePath is not null &&
                    string.Equals(imagePath, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    return game;
                }
            }
        }

        // Pass 1b: executable inside a game folder. Nested game directories are common,
        // so prefer the longest matching LocalPath instead of whichever game is listed first.
        HostGameInfo? bestFolderMatch = null;
        int bestFolderLength = -1;
        foreach (HostGameInfo game in games)
        {
            string? localPath = NormalizePath(game.LocalPath);
            if (localPath is null)
            {
                continue;
            }

            foreach (ProcessSnapshot process in snapshots)
            {
                string? imagePath = NormalizePath(process.ImagePath);
                if (imagePath is null || !IsPathInsideDirectory(imagePath, localPath))
                {
                    continue;
                }

                if (localPath.Length > bestFolderLength)
                {
                    bestFolderMatch = game;
                    bestFolderLength = localPath.Length;
                }

                break;
            }
        }

        if (bestFolderMatch is not null)
        {
            return bestFolderMatch;
        }

        // Pass 2: process-name fallback. This is only safe when a name maps to exactly one
        // catalog game; generic names such as game.exe must never produce an ambiguous guess.
        var examinedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcessSnapshot process in snapshots)
        {
            if (!examinedNames.Add(process.ProcessName))
            {
                continue;
            }

            HostGameInfo? uniqueMatch = null;
            int matchCount = 0;
            foreach (HostGameInfo game in games)
            {
                if (!MatchesProcessName(game, process.ProcessName))
                {
                    continue;
                }

                uniqueMatch = game;
                matchCount++;
                if (matchCount > 1)
                {
                    break;
                }
            }

            if (matchCount == 1)
            {
                return uniqueMatch;
            }
        }

        return null;
    }

    private static bool MatchesProcessName(HostGameInfo game, string processName)
    {
        string normalizedProcessName = NormalizeProcessName(processName);
        if (normalizedProcessName.Length == 0)
        {
            return false;
        }

        string? exePath = NormalizePath(game.ExePath);
        if (exePath is not null)
        {
            string exeStem = NormalizeProcessName(Path.GetFileNameWithoutExtension(exePath));
            if (exeStem.Length > 0 &&
                string.Equals(exeStem, normalizedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string configuredName = NormalizeProcessName(game.ProcessName);
        return configuredName.Length > 0 &&
               string.Equals(configuredName, normalizedProcessName, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        string normalized = processName.Trim().Trim('"');
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Substring(0, normalized.Length - 4);
        }

        return normalized.Trim();
    }

    private static bool IsPathInsideDirectory(string imagePath, string directoryPath)
    {
        string directoryWithSeparator = directoryPath.EndsWith('\\')
            ? directoryPath
            : directoryPath + "\\";
        return imagePath.StartsWith(directoryWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string normalized = path.Trim().Replace('/', '\\').TrimEnd('\\');
        return normalized.Length == 0 ? null : normalized;
    }

    private static string? TryGetProcessImagePath(int processId)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
            {
                return buffer.ToString(0, size);
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try
                {
                    CloseHandle(handle);
                }
                catch
                {
                    // Ignore handle close errors.
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        int desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr processHandle,
        int flags,
        StringBuilder exeName,
        ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private sealed class ActiveGameEntry
    {
        public Guid GameUuid { get; init; }
        public string? GameName { get; init; }
        public DateTimeOffset StartedAt { get; init; }
    }

    private sealed class RecentlyStoppedGame
    {
        public Guid GameUuid { get; init; }
        public string? GameName { get; init; }
        public DateTimeOffset StoppedAt { get; init; }
    }

    private sealed class ProcessSnapshot
    {
        public string ProcessName { get; init; } = string.Empty;
        public string? ImagePath { get; init; }
    }
}
