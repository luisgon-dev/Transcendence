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
