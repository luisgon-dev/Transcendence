\set ON_ERROR_STOP on
INSERT INTO "Patches" ("Version", "ReleaseDate", "DetectedAt", "IsActive")
VALUES ('99.0', now() - interval '21 days', now(), false)
ON CONFLICT ("Version") DO NOTHING;

CREATE TEMP TABLE research_games AS
SELECT gen_random_uuid() AS match_id, patch, region, n,
       CASE WHEN patch='99.0' THEN 40 ELSE 50 END AS pre_match_games,
       CASE WHEN patch='99.0' THEN 20 ELSE 30 END AS pre_match_wins
FROM (VALUES ('99.0'),('99.1')) p(patch)
CROSS JOIN (VALUES ('NA1'),('EUW1')) r(region)
CROSS JOIN generate_series(1,60) g(n);

INSERT INTO historical."ParticipantFacts" (
  "SchemaVersion","MatchId","SourceParticipantId","ParticipantId","TeamId","ChampionId","Role","Patch","PlatformRegion",
  "MatchDate","DurationSeconds","Win","PhysicalDamage","MagicDamage","TrueDamage","GoldEarned","Cs","VisionScore",
  "OpponentChampionId","GoldDiffAt15","XpDiffAt15","CsDiffAt15","ItemIds","RankTier","RankObservedAtUtc","RankProvenance"
)
SELECT 1,g.match_id,gen_random_uuid(),CASE WHEN side=100 THEN 1 ELSE 6 END,side,
       CASE WHEN side=100 THEN 103 ELSE 112 END,'MIDDLE',patch,region,
       (extract(epoch FROM now() - interval '2 days')*1000)::bigint,1800,
       CASE WHEN side=100 THEN n<=pre_match_wins ELSE n>pre_match_wins END,
       2000,18000,1000,13000,190,18,
       CASE WHEN side=100 THEN 112 ELSE 103 END,CASE WHEN side=100 THEN 250 ELSE -250 END,
       CASE WHEN side=100 THEN 400 ELSE -400 END,CASE WHEN side=100 THEN 15 ELSE -15 END,
       CASE WHEN side=100 AND n%2=0 THEN ARRAY[3001,3002] WHEN side=100 THEN ARRAY[3001] ELSE ARRAY[3002] END,
       CASE WHEN n<=pre_match_games THEN 'GOLD' WHEN n%2=0 THEN 'EMERALD' ELSE NULL END,
       CASE WHEN n<=pre_match_games THEN now()-interval '2 days 1 hour' WHEN n%2=0 THEN now()-interval '1 day' ELSE NULL END,
       CASE WHEN n<=pre_match_games THEN 1 WHEN n%2=0 THEN 3 ELSE 0 END
FROM research_games g CROSS JOIN (VALUES (100),(200)) team(side);

WITH facts AS (
  SELECT f.* FROM historical."ParticipantFacts" f JOIN research_games g ON f."MatchId"=g.match_id
), dimensional AS (
  SELECT f.*,0 AS dimension,0 AS dimension_id FROM facts f
  UNION ALL SELECT f.*,1,f."OpponentChampionId" FROM facts f
  UNION ALL SELECT f.*,2,item_id FROM facts f CROSS JOIN LATERAL unnest(f."ItemIds") i(item_id)
)
INSERT INTO historical."ResearchStats" (
  "SchemaVersion","Patch","PlatformRegion","Role","ChampionId","RankTier","RankProvenance","Dimension","DimensionId",
  "Games","Wins","LaneGames","GoldDiffAt15Sum","XpDiffAt15Sum","CsDiffAt15Sum","UpdatedAtUtc"
)
SELECT 1,"Patch","PlatformRegion","Role","ChampionId",coalesce("RankTier",''),"RankProvenance",dimension,dimension_id,
       count(*),count(*) FILTER (WHERE "Win"),count("GoldDiffAt15"),sum("GoldDiffAt15"),sum("XpDiffAt15"),sum("CsDiffAt15"),now()
FROM dimensional
GROUP BY "Patch","PlatformRegion","Role","ChampionId",coalesce("RankTier",''),"RankProvenance",dimension,dimension_id
ON CONFLICT ("SchemaVersion","Patch","PlatformRegion","Role","ChampionId","RankTier","RankProvenance","Dimension","DimensionId") DO UPDATE
SET "Games"=excluded."Games", "Wins"=excluded."Wins", "LaneGames"=excluded."LaneGames", "GoldDiffAt15Sum"=excluded."GoldDiffAt15Sum",
    "XpDiffAt15Sum"=excluded."XpDiffAt15Sum", "CsDiffAt15Sum"=excluded."CsDiffAt15Sum", "UpdatedAtUtc"=excluded."UpdatedAtUtc";

INSERT INTO historical."CoverageStats" ("SchemaVersion","Patch","PlatformRegion","Role","RankTier","RankProvenance","Games","UpdatedAtUtc")
SELECT 1,"Patch","PlatformRegion","Role",coalesce("RankTier",''),"RankProvenance",count(*),now()
FROM historical."ParticipantFacts" f JOIN research_games g ON f."MatchId"=g.match_id
GROUP BY "Patch","PlatformRegion","Role",coalesce("RankTier",''),"RankProvenance"
ON CONFLICT ("SchemaVersion","Patch","PlatformRegion","RankTier","Role","RankProvenance") DO UPDATE SET "Games"=excluded."Games","UpdatedAtUtc"=excluded."UpdatedAtUtc";
