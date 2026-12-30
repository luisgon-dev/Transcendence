namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class ChampionBuildRefreshScope
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public DateTime AttemptedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public Guid AttemptId { get; set; }
    public int EligibleGames { get; set; }
    public Guid PublishedRevision { get; set; }
}
