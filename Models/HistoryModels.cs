namespace PotatoVN.ScreenshotAlbum.Models;

internal enum MatchConfidence
{
    Exact,
    High,
    MultiCandidate,
    Unmatched
}

internal sealed class PlaySessionInterval
{
    public Guid GameUuid { get; init; }

    public DateTimeOffset Start { get; init; }

    public DateTimeOffset End { get; init; }

    public string? EndReason { get; init; }
}

internal sealed class HistoryCandidate
{
    public Guid GameUuid { get; init; }

    public string DisplayName { get; init; } = string.Empty;

    public int DailyMinutes { get; init; }

    public string Reason { get; init; } = string.Empty;
}

internal sealed class HistoryScreenshotItem
{
    public string SourcePath { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public long FileSize { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public string Sha256Prefix { get; init; } = string.Empty;

    public bool IsWindowsNative { get; set; }

    public bool AlreadyIndexed { get; set; }

    public bool IsArchivedUnclassified { get; set; }

    public string? ExistingRecordId { get; set; }

    public MatchConfidence Confidence { get; set; } = MatchConfidence.Unmatched;

    public Guid? SuggestedGameUuid { get; set; }

    public string? SuggestedGameName { get; set; }

    public string MatchReason { get; set; } = string.Empty;

    public string AttributionSource { get; set; } = AttributionSources.Unclassified;

    public List<HistoryCandidate> Candidates { get; set; } = new();

    public Guid? SelectedGameUuid { get; set; }

    public bool SelectedForArchive { get; set; } = true;
}

internal sealed class HistoryDuplicateItem
{
    public string SourcePath { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public long FileSize { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public string MatchedRelativePath { get; init; } = string.Empty;

    public string MatchedOriginalFileName { get; init; } = string.Empty;
}

internal sealed class HistoryCluster
{
    public string ClusterId { get; init; } = string.Empty;

    public DateOnly Date { get; init; }

    public DateTimeOffset StartTime { get; init; }

    public DateTimeOffset EndTime { get; init; }

    public MatchConfidence OverallConfidence { get; set; }

    public Guid? SuggestedGameUuid { get; set; }

    public string? SuggestedGameName { get; set; }

    public string SummaryReason { get; set; } = string.Empty;

    public bool IsArchivedUnclassified { get; set; }

    public List<HistoryCandidate> DayCandidates { get; set; } = new();

    public List<HistoryScreenshotItem> Items { get; set; } = new();
}

internal sealed class HistoryScanPlan
{
    public string SourceDirectory { get; set; } = string.Empty;

    public int TotalMatchedFiles { get; set; }

    public int AlreadyIndexedCount { get; set; }

    public int IgnoredCount { get; set; }

    public int UnclassifiedArchivedCount { get; set; }

    public int ExactCount { get; set; }

    public int HighCount { get; set; }

    public int MultiCandidateCount { get; set; }

    public int UnmatchedCount { get; set; }

    public int LoadedPlaySessionsCount { get; set; }

    public List<HistoryDuplicateItem> DuplicateItems { get; set; } = new();

    public List<HistoryScreenshotItem> IgnoredItems { get; set; } = new();

    public List<HistoryCluster> Clusters { get; set; } = new();
}

internal sealed class BatchArchiveProgress
{
    public int Processed { get; set; }

    public int Total { get; set; }

    public int Succeeded { get; set; }

    public int Skipped { get; set; }

    public int Failed { get; set; }

    public string CurrentFileName { get; set; } = string.Empty;
}

internal sealed class BatchArchiveResult
{
    public int TotalRequested { get; set; }

    public int Succeeded { get; set; }

    public int Skipped { get; set; }

    public int Failed { get; set; }

    public List<string> Errors { get; set; } = new();
}
