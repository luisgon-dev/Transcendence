using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.Data.Models.LoL.Match;

public class MatchParticipant
{
    public Guid Id { get; set; }

    // Foreign keys
    public Guid MatchId { get; set; }
    public required Match Match { get; set; }

    public Guid SummonerId { get; set; }
    public required Summoner Summoner { get; set; }

    // Core identifiers
    public string? Puuid { get; set; } // denormalized for quick joins/filtering when needed
    public int ParticipantId { get; set; } // Riot participantId (1..10), used for timeline joins
    public int TeamId { get; set; } // 100 or 200
    public int ChampionId { get; set; }

    // Position/role
    public string? TeamPosition { get; set; } // TOP/JUNGLE/MIDDLE/BOTTOM/UTILITY or reported position

    // Outcome
    public bool Win { get; set; }
    public bool? GameEndedInEarlySurrender { get; set; }
    public bool? GameEndedInSurrender { get; set; }
    public bool? TeamEarlySurrendered { get; set; }

    // Basic combat/economy
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public int Assists { get; set; }
    public int ChampLevel { get; set; }
    public int GoldEarned { get; set; }
    public int TotalDamageDealtToChampions { get; set; }
    public int PhysicalDamageDealtToChampions { get; set; }
    public int MagicDamageDealtToChampions { get; set; }
    public int TrueDamageDealtToChampions { get; set; }
    public int VisionScore { get; set; }
    public int TotalMinionsKilled { get; set; }
    public int NeutralMinionsKilled { get; set; }

    // Database-owned token for committed loadout changes; legacy rows need no eager rewrite.
    public Guid? LoadoutRevision { get; set; }

    // Spells
    public int SummonerSpell1Id { get; set; }
    public int SummonerSpell2Id { get; set; }

    public ICollection<MatchParticipantRune> Runes { get; set; } = new List<MatchParticipantRune>();
    public ICollection<MatchParticipantItem> Items { get; set; } = new List<MatchParticipantItem>();
}
