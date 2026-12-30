namespace Transcendence.Data.Models.LoL.Analytics;

public sealed class ChampionBuildWork
{
    public Guid Id { get; set; }
    public string Patch { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public int Buckets { get; set; }
}

public sealed class ChampionBuildWorkPage
{
    public Guid WorkId { get; set; }
    public int Bucket { get; set; }
    public int Number { get; set; }
    public byte[] Members { get; set; } = [];
    public string? Revision { get; set; }
    public byte[]? Inputs { get; set; }
}
