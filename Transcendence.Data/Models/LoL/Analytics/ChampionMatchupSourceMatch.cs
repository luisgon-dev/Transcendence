namespace Transcendence.Data.Models.LoL.Analytics;

/// <summary>
/// Durable source-materialization ledger. Timeline backfill can advance
/// <see cref="LatestTimelineDerivedAtUtc"/> and cause only that match's narrow facts to be rebuilt.
/// </summary>
public class ChampionMatchupSourceMatch
{
    public Guid MatchId { get; set; }
    public string Patch { get; set; } = "";
    public int ParticipantCount { get; set; }
    public int TimelineSnapshotCount { get; set; }
    public DateTime? LatestTimelineDerivedAtUtc { get; set; }
    public DateTime? SourceFetchedAtUtc { get; set; }
    public DateTime? SourceTimelineSuccessAtUtc { get; set; }
    public DateTime ProcessedAtUtc { get; set; }
}

public sealed class ChampionMatchupSourceScanCursor
{
    public string Patch { get; set; } = "";
    public string Scope { get; set; } = "";
    public long? LastMatchDate { get; set; }
    public Guid? LastMatchId { get; set; }
    public DateTime? LastSourceAtUtc { get; set; }
    public DateTime? ScanUpperBoundUtc { get; set; }
    public DateTime? LastCompletedAtUtc { get; set; }
}
