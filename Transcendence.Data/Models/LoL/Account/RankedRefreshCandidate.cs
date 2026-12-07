namespace Transcendence.Data.Models.LoL.Account;

public sealed class RankedRefreshCandidate
{
    public Guid SummonerId { get; set; }
    public string PlatformRegion { get; set; } = "";
    public string Tier { get; set; } = "";
    public bool Active { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class RankedRefreshChange
{
    public long Id { get; set; }
    public Guid SummonerId { get; set; }
}

public sealed class RankedRefreshCursor
{
    public int Id { get; set; }
    public Guid? LastSummonerId { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}
