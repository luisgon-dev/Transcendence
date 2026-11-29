using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.Service.Core.Services.Draft;
public sealed record DraftPick(int ChampionId, string? Role);

public sealed record DraftAnalysisRequest(
    string Role,
    IReadOnlyList<DraftPick> Allies,
    IReadOnlyList<DraftPick> Enemies,
    IReadOnlyList<int> Bans,
    IReadOnlyList<int> ChampionPool,
    string? RankTier = null,
    string? Region = null,
    string? Patch = null,
    int? LocalChampionId = null);

public sealed record DraftEvidenceScope(
    string Patch, string RankTier, string Region, string RankProvenance, string Source);

public sealed record DraftObservedRate(
    int Games, int Wins, double WinRate, double ConfidenceLow, double ConfidenceHigh,
    bool IsLowSample, DraftEvidenceScope Scope);

public sealed record DraftDamageProfile(
    int Games, double PhysicalShare, double MagicShare, double TrueShare, double MeanTotalDamage, DraftEvidenceScope Scope);

public sealed record DraftRoleEvidence(
    string Role, double PlayShare, DraftObservedRate Observed, DraftDamageProfile? Damage);

public sealed record DraftChampion(
    int ChampionId, string Name, string Alias,
    IReadOnlyList<string> Classes, IReadOnlyList<string> Capabilities,
    bool CapabilitiesReviewed, IReadOnlyList<DraftRoleEvidence> Roles);

public sealed record DraftCatalogResponse(
    AnalyticsPatchSelection PatchSelection, string? CatalogPatch,
    string RankTier, string Region, DateTime? ComputedAtUtc,
    IReadOnlyList<PublishedAnalyticsPatchOptionDto> Patches,
    IReadOnlyList<DraftChampion> Champions);

public sealed record DraftPairEvidence(
    int PartnerChampionId, string PartnerRole, string PairType,
    DraftObservedRate Observed, DraftObservedRate? Baseline,
    double? Delta, string Signal, int? FocalChampionId = null, string? FocalRole = null);

public sealed record DraftBlindPickEvidence(
    int SupportedMatchups, int FavorableMatchups, int UnfavorableMatchups,
    int UnresolvedMatchups, int LaneGames, DraftEvidenceScope? Scope);

public sealed record DraftComposition(
    int PickCount, int ReviewedPicks,
    IReadOnlyList<string> UnfilledRoles, int UnknownRolePicks,
    int DamageProfileCount, double? PhysicalShare, double? MagicShare, double? TrueShare,
    IReadOnlyList<int> Frontline, IReadOnlyList<int> Engage, IReadOnlyList<int> Peel,
    IReadOnlyList<int> Scaling, IReadOnlyList<string> Observations, DraftEvidenceScope? DamageScope);

public sealed record DraftCandidate(
    int ChampionId, string Name, string Alias, string Role, bool InChampionPool,
    DraftObservedRate? RoleEvidence, IReadOnlyList<string> FlexRoles,
    DraftPairEvidence? LaneMatchup, IReadOnlyList<DraftPairEvidence> AllySynergies,
    DraftBlindPickEvidence BlindPick, IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> AddedCapabilities, IReadOnlyList<string> Explanations);

public sealed record DraftPoolCoverage(
    IReadOnlyList<int> ChampionIds, int SupportedRolePicks,
    int BlindPickOptions, IReadOnlyList<int> CoveredOpponents,
    IReadOnlyList<int> ChallengingOpponents, IReadOnlyList<int> UnresolvedOpponents,
    IReadOnlyList<int> ComplementaryChampionIds, DraftEvidenceScope? MatchupScope,
    IReadOnlyList<DraftPoolBlindOption> BlindOptions,
    IReadOnlyList<DraftPoolAddition> ComplementaryOptions);

public sealed record DraftPoolBlindOption(int ChampionId, DraftBlindPickEvidence Evidence);
public sealed record DraftPoolAddition(int ChampionId, IReadOnlyList<int> FavorableOpponentIds, int PairGames);

public sealed record DraftAnalysisResponse(
    AnalyticsPatchSelection PatchSelection, string RankTier, string Region, string Role,
    DraftComposition Allies, DraftComposition Enemies, IReadOnlyList<DraftCandidate> Candidates,
    IReadOnlyList<DraftPairEvidence> ObservedAllyPairs, DraftPoolCoverage Pool,
    IReadOnlyList<string> EvidenceNotes);

public sealed record DraftPoolEntry(
    int ChampionId, string Role, int Games, int Wins, double WinRate, long LastPlayedAt);

public sealed record DraftPersonalPoolResponse(
    bool LinkedAccount, bool HasTrackedHistory, int SampledMatches, int Limit,
    long? OldestMatchAt, long? LatestMatchAt, IReadOnlyList<DraftPoolEntry> Entries,
    IReadOnlyList<DraftPoolRoleHistory> Roles);

public sealed record DraftPoolRoleHistory(
    string Role, int AssignedGames, int UniqueChampions, double TopThreeGameShare, int ChampionsUnderThreeGames);

public sealed record DraftScenarioWriteRequest(string Name, DraftAnalysisRequest Draft, Guid? Revision = null);
public sealed record DraftScenarioDto(
    Guid Id, string Name, DraftAnalysisRequest Draft, Guid Revision, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

public sealed record DraftBuildResponse(
    AnalyticsPatchSelection PatchSelection,
    string RankTier, string Region, string Role,
    BuildLabResponse? BuildLab,
    ChampionScopedSection<ChampionBuildsResponse> RankedBuilds,
    IReadOnlyList<DraftSituationalItem> SituationalItems,
    IReadOnlyList<string> EvidenceNotes);

public sealed record DraftSituationalItem(
    int ItemId, string Name, string Reason, string StageLabel,
    double Games, double AdjustedWinRate, bool IsFallback, string Scope);
