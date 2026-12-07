CREATE DATABASE IF NOT EXISTS research;

CREATE TABLE IF NOT EXISTS research.slices_v1
(
    ChampionId Int32,
    Generation UUID,
    Patch LowCardinality(String),
    PlatformRegion LowCardinality(String),
    Role LowCardinality(String),
    RankTier LowCardinality(String),
    RankProvenance Int32,
    Dimension Int32,
    DimensionId Int32,
    Games Int64,
    Wins Int64,
    LaneGames Int64,
    GoldDiffAt15Sum Int64
)
ENGINE = MergeTree
PARTITION BY ChampionId
ORDER BY (ChampionId, Generation, Dimension, Patch, Role, PlatformRegion, RankProvenance, RankTier, DimensionId);

CREATE TABLE IF NOT EXISTS research.stage_v1 AS research.slices_v1;

CREATE TABLE IF NOT EXISTS research.build_participants_v1
(
    ChampionId Int32,
    Role LowCardinality(String),
    Patch LowCardinality(String),
    Generation FixedString(64),
    Id UUID,
    MatchGuid UUID,
    ParticipantId Int32,
    Win Bool,
    Spell1 Int32,
    Spell2 Int32,
    Region LowCardinality(String),
    RankTiers Array(String),
    Items Array(Int32),
    Runes String
)
ENGINE = MergeTree
PARTITION BY (ChampionId, Role)
ORDER BY (ChampionId, Role, Patch, Generation, Region, Id);

CREATE TABLE IF NOT EXISTS research.build_participants_stage_v1 AS research.build_participants_v1;

CREATE TABLE IF NOT EXISTS research.match_decisions_v1
(
    Patch LowCardinality(String),
    ChampionId Int32,
    MatchId UUID,
    Revision Int64,
    Present Bool,
    Region LowCardinality(String),
    Decisions Array(Tuple(ChampionId Int32, Role String, Opponent Int32, PrefixHash Int64,
        Family Int16, Stage Int16, ActionKey String, GoldBucket Int16, Win Bool, TimingSeconds Int64, Narrow Bool))
)
ENGINE = ReplacingMergeTree(Revision)
PARTITION BY Patch
ORDER BY (Patch, ChampionId, MatchId);
