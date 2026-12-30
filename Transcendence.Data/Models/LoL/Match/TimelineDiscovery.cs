namespace Transcendence.Data.Models.LoL.Match;

public sealed class TimelineDiscoveryCursor
{
    public bool Fresh { get; set; }
    public string Scope { get; set; } = "";
    public Guid LastId { get; set; }
    public long LastMatchDate { get; set; }
    public DateTime LastFetchedAtUtc { get; set; }
    public DateTime? LastDispatchAtUtc { get; set; }
}

public sealed class TimelineDiscoveryWork
{
    public Guid MatchId { get; set; }
    public bool Fresh { get; set; }
    public DateTime DueAtUtc { get; set; }
    public Guid? Token { get; set; }
}
