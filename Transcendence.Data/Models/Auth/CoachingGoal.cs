namespace Transcendence.Data.Models.Auth;

public sealed class CoachingGoal
{
    public Guid Id { get; set; }
    public Guid UserAccountId { get; set; }
    public Guid SummonerId { get; set; }
    public string Metric { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public double Target { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
