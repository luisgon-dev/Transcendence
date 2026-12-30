namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class ProPlayratePlayer
{
    public string Patch { get; set; } = "";
    public string Puuid { get; set; } = "";
    public string? Counts { get; set; }
}

public sealed class ProPlayrateChange
{
    public Guid Id { get; set; }
    public Guid MatchId { get; set; }
    public string Players { get; set; } = "[]";
    public string? RemovedPatch { get; set; }
    public bool ResolveParticipants { get; set; }
}
