\set ON_ERROR_STOP on
\pset pager off
\timing on
SET statement_timeout='120s';
SET work_mem='48MB';
SET max_parallel_workers_per_gather=2;

CREATE TEMP TABLE benchmark_games AS
SELECT gen_random_uuid() AS match_id, n,
       '88.' || (20 + ((n / 10) % 4))::text AS patch,
       (ARRAY['NA1','EUW1','EUN1','KR','BR1','JP1','LA1','LA2','OC1','TR1'])[1+n%10] AS region
FROM generate_series(1,25000) g(n);

INSERT INTO historical."ParticipantFacts" (
 "SchemaVersion","MatchId","SourceParticipantId","ParticipantId","TeamId","ChampionId","Role","Patch","PlatformRegion",
 "MatchDate","DurationSeconds","Win","PhysicalDamage","MagicDamage","TrueDamage","GoldEarned","Cs","VisionScore",
 "OpponentChampionId","GoldDiffAt15","XpDiffAt15","CsDiffAt15","ItemIds","RankTier","RankObservedAtUtc","RankProvenance"
)
SELECT 1,g.match_id,gen_random_uuid(),p+1,CASE WHEN p<5 THEN 100 ELSE 200 END,
       CASE WHEN n%7=0 AND p%5=2 THEN 103 ELSE 1+(n*37+p*13+n/170)%170 END,
       (ARRAY['TOP','JUNGLE','MIDDLE','BOTTOM','UTILITY'])[1+p%5],patch,region,
       1750000000000::bigint+n*60000,1800+n%600,(p<5)=(n%2=0),8000+p*500,9000+n%5000,500+p*10,13000+n%3000,170+n%60,15+n%20,
       CASE WHEN n%7=0 AND p%5=2 THEN 103 ELSE 1+(n*37+((p+5)%10)*13+n/170)%170 END,
       CASE WHEN p<5 THEN 250 ELSE -250 END,CASE WHEN p<5 THEN 400 ELSE -400 END,CASE WHEN p<5 THEN 12 ELSE -12 END,
       ARRAY[3000+(n+p)%220,3000+(n+p+1)%220,3000+(n+p+2)%220,3000+(n+p+3)%220,3000+(n+p+4)%220,3000+(n+p+5)%220],
       CASE WHEN (n/400+p)%4=0 THEN NULL ELSE (ARRAY['IRON','BRONZE','SILVER','GOLD','PLATINUM','EMERALD','DIAMOND','MASTER','GRANDMASTER','CHALLENGER'])[1+(n/40+p)%10] END,
       CASE WHEN (n/400+p)%4=0 THEN NULL WHEN (n/400+p)%4=1 THEN to_timestamp((1750000000000::bigint+n*60000)/1000)-interval '1 hour'
            WHEN (n/400+p)%4=2 THEN to_timestamp((1750000000000::bigint+n*60000)/1000)-interval '5 days'
            ELSE to_timestamp((1750000000000::bigint+n*60000)/1000)+interval '1 hour' END,
       (n/400+p)%4
FROM benchmark_games g CROSS JOIN generate_series(0,9) i(p);

WITH dimensional AS (
 SELECT f.*, 0 AS dimension,0 AS dimension_id FROM historical."ParticipantFacts" f
 UNION ALL SELECT f.*,1,"OpponentChampionId" FROM historical."ParticipantFacts" f WHERE "OpponentChampionId">0
 UNION ALL SELECT f.*,2,item_id FROM historical."ParticipantFacts" f CROSS JOIN LATERAL unnest(f."ItemIds") x(item_id)
)
INSERT INTO historical."ResearchStats" (
 "SchemaVersion","Patch","PlatformRegion","Role","ChampionId","RankTier","RankProvenance","Dimension","DimensionId",
 "Games","Wins","LaneGames","GoldDiffAt15Sum","XpDiffAt15Sum","CsDiffAt15Sum","UpdatedAtUtc"
)
SELECT 1,"Patch","PlatformRegion","Role","ChampionId",coalesce("RankTier",''),"RankProvenance",dimension,dimension_id,
 count(*),count(*) FILTER (WHERE "Win"),count("GoldDiffAt15"),sum("GoldDiffAt15"),sum("XpDiffAt15"),sum("CsDiffAt15"),now()
FROM dimensional GROUP BY "Patch","PlatformRegion","Role","ChampionId",coalesce("RankTier",''),"RankProvenance",dimension,dimension_id;

INSERT INTO historical."CoverageStats" ("SchemaVersion","Patch","PlatformRegion","RankTier","Role","RankProvenance","Games","UpdatedAtUtc")
SELECT 1,"Patch","PlatformRegion",coalesce("RankTier",''),"Role","RankProvenance",count(*),now()
FROM historical."ParticipantFacts" GROUP BY "Patch","PlatformRegion",coalesce("RankTier",''),"Role","RankProvenance";
ANALYZE historical."ParticipantFacts";
ANALYZE historical."ResearchStats";
ANALYZE historical."CoverageStats";

SELECT version();
SELECT count(DISTINCT "MatchId") AS matches,count(*) AS participant_facts,pg_total_relation_size('historical."ParticipantFacts"') AS total_bytes FROM historical."ParticipantFacts";
SELECT count(*) AS research_rollup_rows,pg_total_relation_size('historical."ResearchStats"') AS total_bytes FROM historical."ResearchStats";
SELECT count(*) AS coverage_rows,pg_total_relation_size('historical."CoverageStats"') AS total_bytes FROM historical."CoverageStats";

CREATE TEMP VIEW raw_trend AS
SELECT "Patch",count(*) AS games,count(*) FILTER (WHERE "Win") AS wins,sum("GoldDiffAt15") AS gold
FROM historical."ParticipantFacts" WHERE "SchemaVersion"=1 AND "ChampionId"=103 AND "Role"='MIDDLE' AND "PlatformRegion"='NA1'
 AND "RankProvenance"=1 AND "RankTier" IN ('EMERALD','DIAMOND','MASTER','GRANDMASTER','CHALLENGER')
GROUP BY "Patch";
CREATE TEMP VIEW rollup_trend AS
SELECT "Patch",sum("Games") AS games,sum("Wins") AS wins,sum("GoldDiffAt15Sum") AS gold
FROM historical."ResearchStats" WHERE "SchemaVersion"=1 AND "Games">0 AND "ChampionId"=103 AND "Role"='MIDDLE'
 AND "PlatformRegion"='NA1' AND "RankProvenance"=1 AND "RankTier" IN ('EMERALD','DIAMOND','MASTER','GRANDMASTER','CHALLENGER') AND "Dimension"=0
GROUP BY "Patch";
SELECT NOT EXISTS((SELECT * FROM raw_trend EXCEPT SELECT * FROM rollup_trend) UNION ALL (SELECT * FROM rollup_trend EXCEPT SELECT * FROM raw_trend)) AS exact_trend_equivalence;
SELECT * FROM rollup_trend ORDER BY "Patch";

CREATE TEMP VIEW raw_items AS
SELECT "Patch",item_id,count(*) AS games,count(*) FILTER (WHERE "Win") AS wins
FROM historical."ParticipantFacts" f CROSS JOIN LATERAL unnest(f."ItemIds") item(item_id)
WHERE "SchemaVersion"=1 AND "ChampionId"=103 AND "Role"='MIDDLE' AND "PlatformRegion"='NA1' AND "RankProvenance"=1
 AND "RankTier" IN ('EMERALD','DIAMOND','MASTER','GRANDMASTER','CHALLENGER') GROUP BY "Patch",item_id;
CREATE TEMP VIEW rollup_items AS
SELECT "Patch","DimensionId" AS item_id,sum("Games") AS games,sum("Wins") AS wins
FROM historical."ResearchStats" WHERE "SchemaVersion"=1 AND "Games">0 AND "ChampionId"=103 AND "Role"='MIDDLE'
 AND "PlatformRegion"='NA1' AND "RankProvenance"=1 AND "RankTier" IN ('EMERALD','DIAMOND','MASTER','GRANDMASTER','CHALLENGER') AND "Dimension"=2
GROUP BY "Patch","DimensionId";
SELECT NOT EXISTS((SELECT * FROM raw_items EXCEPT SELECT * FROM rollup_items) UNION ALL (SELECT * FROM rollup_items EXCEPT SELECT * FROM raw_items)) AS exact_item_equivalence;

\echo 'Warm plan: raw compact-fact trend'
EXPLAIN (ANALYZE,BUFFERS) SELECT * FROM raw_trend WHERE "Patch"=ANY(ARRAY['88.20','88.21','88.22','88.23']);
\echo 'Warm plan: published rollup trend'
EXPLAIN (ANALYZE,BUFFERS) SELECT * FROM rollup_trend WHERE "Patch"=ANY(ARRAY['88.20','88.21','88.22','88.23']);
\echo 'Warm plan: raw item adoption'
EXPLAIN (ANALYZE,BUFFERS) SELECT * FROM raw_items WHERE "Patch"=ANY(ARRAY['88.20','88.21','88.22','88.23']);
\echo 'Warm plan: published rollup item adoption'
EXPLAIN (ANALYZE,BUFFERS) SELECT * FROM rollup_items WHERE "Patch"=ANY(ARRAY['88.20','88.21','88.22','88.23']);
\echo 'Warm plan: coverage-aware producer lookup'
EXPLAIN (ANALYZE,BUFFERS) SELECT "RankTier","Role",sum("Games") FROM historical."CoverageStats"
WHERE "SchemaVersion"=1 AND "Patch"='88.20' AND "PlatformRegion"='NA1' AND "RankProvenance"=1 GROUP BY "RankTier","Role";
