namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class BuildLabScanCursor
{
    public string Patch { get; set; } = "";
    public string Mode { get; set; } = "";
    public long? LastMatchDate { get; set; }
    public DateTime? LastTimelineSuccessAtUtc { get; set; }
    public Guid? LastMatchId { get; set; }
    public DateTime? LastCompletedSweepAtUtc { get; set; }
    public DateTime? SweepThroughUtc { get; set; }
    public long? LastBacklog { get; set; }
    public DateTime? LastBacklogSampledAtUtc { get; set; }
    public string? BacklogScope { get; set; }
    public int? SuggestedBatchSize { get; set; }
    public long? LastBatchDurationMs { get; set; }
    public long? LastBatchWalBytes { get; set; }
}
