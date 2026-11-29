namespace Transcendence.Data.Models.LoL.Analytics;
public sealed class DraftChampionRoleStat
{
    public int SchemaVersion { get; set; }
    public string Patch { get; set; } = "";
    public string Region { get; set; } = "";
    public string RankTier { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public int Games { get; set; }
    public int Wins { get; set; }
    public long PhysicalDamage { get; set; }
    public long MagicDamage { get; set; }
    public long TrueDamage { get; set; }
    public int DamageGames { get; set; }
}
public sealed class DraftPairStat
{
    public int SchemaVersion { get; set; }
    public string Patch { get; set; } = "";
    public string RankTier { get; set; } = "";
    public int ChampionId { get; set; }
    public string Role { get; set; } = "";
    public int PartnerChampionId { get; set; }
    public string PartnerRole { get; set; } = "";
    public string PairType { get; set; } = "";
    public int Games { get; set; }
    public int Wins { get; set; }
}
