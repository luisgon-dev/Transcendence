namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class CoachingMatchFact
{
    public Guid MatchId { get; set; }
    public int ParticipantId { get; set; }
    public Guid SummonerId { get; set; }
    public string RiotMatchId { get; set; } = "";
    public long MatchDate { get; set; }
    public int DurationSeconds { get; set; }
    public string Patch { get; set; } = "";
    public string Region { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public int TeamId { get; set; }
    public int? OpponentChampionId { get; set; }
    public string? RankTier { get; set; }
    public string RankProvenance { get; set; } = "Unknown";
    public DateTime? RankObservedAtUtc { get; set; }
    public bool Win { get; set; }
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public int Assists { get; set; }
    public int TotalGold { get; set; }
    public int TotalCs { get; set; }
    public int VisionScore { get; set; }
    public int DamageToChampions { get; set; }
    public double? KillParticipation { get; set; }
    public int? CsAt15 { get; set; }
    public int? GoldDiffAt15 { get; set; }
    public int? XpDiffAt15 { get; set; }
    public int? CsDiffAt15 { get; set; }
    public int? DeathsBefore15 { get; set; }
    public int? FirstLegendarySeconds { get; set; }
    public double? CsPerMin15To25 { get; set; }
    public bool HasTimeline { get; set; }
}

public sealed class CoachingMatchMaterialization
{
    public Guid MatchId { get; set; }
    public int Version { get; set; }
    public DateTime? SourceFetchedAtUtc { get; set; }
    public int SourceTimelineSchemaVersion { get; set; }
    public DateTime? SourceTimelineSuccessAtUtc { get; set; }
    public DateTime? TimelineCapturedAtUtc { get; set; }
    public DateTime MaterializedAtUtc { get; set; }
}

public sealed class CoachingScanCursor
{
    public string Scope { get; set; } = "";
    public long? LastMatchDate { get; set; }
    public DateTime? LastSourceAtUtc { get; set; }
    public DateTime? ScanUpperBoundUtc { get; set; }
    public DateTime? LastVisitedAtUtc { get; set; }
    public Guid? LastMatchId { get; set; }
    public DateTime? LastCompletedSweepAtUtc { get; set; }
}

public sealed class CoachingPriorityWork
{
    public Guid MatchId { get; set; }
    public Guid Generation { get; set; }
    public DateTime RequestedAtUtc { get; set; }
    public DateTime NotBeforeUtc { get; set; }
}

public sealed class CoachingTimelinePayload
{
    public Guid MatchId { get; set; }
    public int CaptureVersion { get; set; }
    public DateTime CapturedAtUtc { get; set; }
    public byte[] Payload { get; set; } = [];
    public bool EventCoverageComplete { get; set; }
}

public sealed class CoachingBenchmarkWork
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public DateTime DirtyAtUtc { get; set; }
}

public sealed class CoachingBenchmarkSnapshot
{
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public int Version { get; set; }
    public int Games { get; set; }
    public DateTime ComputedAtUtc { get; set; }
    public bool SampleLimited { get; set; }
    public string PayloadJson { get; set; } = "";
}
