namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class BuildLabMatchFact
{
    public string Patch { get; set; } = "";
    public Guid MatchId { get; set; }
    public DateTime SourceRevision { get; set; }
    public bool Fresh { get; set; }
    public bool NeedsCapture { get; set; }
    public bool NeedsPublication { get; set; }
    public DateTime? CapturedRevision { get; set; }
    public DateTime? PublishedRevision { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public string[] ChangedScopes { get; set; } = [];
    public bool NeedsInvalidation { get; set; }
    public byte[]? Payload { get; set; }
    public int[] Champions { get; set; } = [];
}
