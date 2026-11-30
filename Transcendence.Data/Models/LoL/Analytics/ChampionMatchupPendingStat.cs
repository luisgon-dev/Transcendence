namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class ChampionMatchupPendingStat
{
    public Guid SnapshotId { get; set; }
    public int ChampionId { get; set; }
    public string RankTier { get; set; } = "";
    public string Role { get; set; } = "";
    public int OpponentChampionId { get; set; }
    public int Games { get; set; }
    public int Wins { get; set; }
    public int TimelineGames { get; set; }
    public long SumGoldDiffAt15 { get; set; }
    public long SumXpDiffAt15 { get; set; }
    public DateTime? LatestTimelineAtUtc { get; set; }
}
