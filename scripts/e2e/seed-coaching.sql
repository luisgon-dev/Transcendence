INSERT INTO "CoachingMatchFacts" (
  "MatchId", "ParticipantId", "SummonerId", "RiotMatchId", "MatchDate", "DurationSeconds", "Patch", "Region",
  "ChampionId", "Role", "TeamId", "RankProvenance", "Win", "Kills", "Deaths", "Assists", "TotalGold", "TotalCs",
  "VisionScore", "DamageToChampions", "CsAt15", "FirstLegendarySeconds", "CsPerMin15To25", "HasTimeline"
)
SELECT mp."MatchId", mp."ParticipantId", mp."SummonerId", m."MatchId", m."MatchDate", m."Duration", m."Patch", m."PlatformRegion",
       mp."ChampionId", mp."TeamPosition", mp."TeamId", 'Unknown', mp."Win", mp."Kills", mp."Deaths", mp."Assists", mp."GoldEarned",
       mp."TotalMinionsKilled" + mp."NeutralMinionsKilled", mp."VisionScore", mp."TotalDamageDealtToChampions", 120, 720, 6.0, true
FROM "MatchParticipants" mp JOIN "Matches" m ON m."Id" = mp."MatchId"
WHERE m."Patch"='99.1' AND m."QueueId"=420 AND m."Status"=1 AND m."MatchId" LIKE 'NA1_PERF_%'
ON CONFLICT ("MatchId", "SummonerId") DO NOTHING;

INSERT INTO "CoachingTimelinePayloads" ("MatchId", "CaptureVersion", "CapturedAtUtc", "Payload", "EventCoverageComplete")
SELECT DISTINCT f."MatchId", 1, now(), decode(
  '1b850300c4afe9faaa7f35c592f8765f5498404c0e4e6cfe6ff63cad8f1c6dc4b5682d903c6b3f8f12680bcf5b7c4681dc3bdb26d1609bb4c8736836be8fb6300bd3bba3616166aa307b3fee01e7aab546a072a6535875b3b911f8b162ca82bfb628b8cc8d0593c078ee78528daa774a45e147171a2c058aa1d5e0904860351aaa99bdf04e5546ed9f56e09448600d969268ffb31770b34544449896ef9312b84f65161c87c0506c4621d1471ea629083d10076de9c5ab102331d1c7d4a90c074829963e313ad18354b3449f849dca846ce94d6f242382277a924d38127b6adc8c1f51966c70f533fe4553f51a8cb783c7e3bffbeb83a3936308a8cc0db3fecb4595b9aabbd0e07edeb602ce28097f37df0e184777b7cf8f77d77f6f078f5e6eb5b6b2ee425bf0d74f31b04ba251d6fdca19a01e5f86be281a38f6f8a5b709c6b5294cafd56c8dfdcf1e', 'hex'), false
FROM "CoachingMatchFacts" f WHERE f."Patch"='99.1'
ON CONFLICT ("MatchId") DO NOTHING;

INSERT INTO "CoachingMatchMaterializations" ("MatchId", "Version", "SourceFetchedAtUtc", "SourceTimelineSchemaVersion", "TimelineCapturedAtUtc", "MaterializedAtUtc")
SELECT p."MatchId", 1, m."FetchedAt", 0, p."CapturedAtUtc", now() FROM "CoachingTimelinePayloads" p
JOIN "Matches" m ON m."Id"=p."MatchId" WHERE m."Patch"='99.1'
ON CONFLICT ("MatchId") DO NOTHING;

WITH scope AS (
  SELECT "Patch", "ChampionId", "Role", count(*)::int AS games, count(DISTINCT "SummonerId")::int AS players
  FROM "CoachingMatchFacts" WHERE "Patch"='99.1' GROUP BY "Patch", "ChampionId", "Role"
  HAVING count(*) >= 50 AND count(DISTINCT "SummonerId") >= 20
)
INSERT INTO "CoachingBenchmarkSnapshots" ("Patch", "ChampionId", "Role", "Version", "Games", "ComputedAtUtc", "SampleLimited", "PayloadJson")
SELECT "Patch", "ChampionId", "Role", 1, games, now(), false,
  jsonb_build_object('cohorts', jsonb_build_array(jsonb_build_object('rankTier',NULL,'opponentChampionId',NULL,
     'games',games,'players',players,'distributions',jsonb_build_array(
       jsonb_build_object('metric','csAt15','samples',games,'players',players,'mean',120,'median',120,'lowerQuartile',120,'upperQuartile',120),
       jsonb_build_object('metric','firstLegendarySeconds','samples',games,'players',players,'mean',720,'median',720,'lowerQuartile',720,'upperQuartile',720),
       jsonb_build_object('metric','csPerMin15To25','samples',games,'players',players,'mean',6,'median',6,'lowerQuartile',6,'upperQuartile',6)
     ))))::text
FROM scope ON CONFLICT ("Patch", "ChampionId", "Role") DO UPDATE SET "PayloadJson"=excluded."PayloadJson", "ComputedAtUtc"=excluded."ComputedAtUtc";
