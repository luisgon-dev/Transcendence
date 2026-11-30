using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal static class HistoricalResearchAccumulator
{
    internal sealed record SliceKey(string Patch, string PlatformRegion, string Role, int ChampionId, string RankTier,
        RankObservationProvenance RankProvenance, HistoricalResearchDimension Dimension, int DimensionId);

    internal sealed class SliceDelta(SliceKey key)
    {
        public string Patch => key.Patch;
        public string PlatformRegion => key.PlatformRegion;
        public string Role => key.Role;
        public int ChampionId => key.ChampionId;
        public string RankTier => key.RankTier;
        public int RankProvenance => (int)key.RankProvenance;
        public int Dimension => (int)key.Dimension;
        public int DimensionId => key.DimensionId;
        public long Games { get; set; }
        public long Wins { get; set; }
        public long LaneGames { get; set; }
        public long GoldDiffAt15Sum { get; set; }
        public long XpDiffAt15Sum { get; set; }
        public long CsDiffAt15Sum { get; set; }
        public bool Changed => Games != 0 || Wins != 0 || LaneGames != 0 || GoldDiffAt15Sum != 0 || XpDiffAt15Sum != 0 || CsDiffAt15Sum != 0;

        public void Add(HistoricalParticipantFact fact, int sign)
        {
            Games += sign;
            if (fact.Win) Wins += sign;
            if (fact.GoldDiffAt15 is { } gold && fact.XpDiffAt15 is { } xp && fact.CsDiffAt15 is { } cs)
            {
                LaneGames += sign;
                GoldDiffAt15Sum += (long)sign * gold;
                XpDiffAt15Sum += (long)sign * xp;
                CsDiffAt15Sum += (long)sign * cs;
            }
        }
    }

    internal static IReadOnlyList<SliceDelta> ComputeDeltas(IEnumerable<HistoricalParticipantFact> previous,
        IEnumerable<HistoricalParticipantFact> replacement)
    {
        var deltas = new Dictionary<SliceKey, SliceDelta>();
        foreach (var (facts, sign) in new[] { (previous, -1), (replacement, 1) })
        foreach (var fact in facts)
        {
            if (fact.ChampionId <= 0) continue;
            void Count(HistoricalResearchDimension dimension, int id)
            {
                var key = new SliceKey(fact.Patch, fact.PlatformRegion, fact.Role, fact.ChampionId, fact.RankTier ?? "",
                    fact.RankProvenance, dimension, id);
                if (!deltas.TryGetValue(key, out var delta)) deltas.Add(key, delta = new(key));
                delta.Add(fact, sign);
            }
            Count(HistoricalResearchDimension.Champion, 0);
            if (fact.OpponentChampionId is > 0) Count(HistoricalResearchDimension.Matchup, fact.OpponentChampionId.Value);
            foreach (var itemId in fact.ItemIds.Where(x => x > 0).Distinct()) Count(HistoricalResearchDimension.Item, itemId);
        }
        return deltas.Values.Where(x => x.Changed).ToArray();
    }

    public static async Task AccumulateAsync(TranscendenceContext db, IReadOnlyCollection<HistoricalParticipantFact> previous,
        IReadOnlyCollection<HistoricalParticipantFact> replacement, CancellationToken ct)
    {
        await AccumulateCoverageAsync(db, previous, replacement, ct);
        var deltas = ComputeDeltas(previous, replacement);
        if (deltas.Count == 0) return;
        var now = DateTime.UtcNow;
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            foreach (var batch in deltas.Chunk(1000))
                await db.Database.ExecuteSqlRawAsync("""
                    INSERT INTO historical."ResearchStats" AS current
                      ("SchemaVersion","Patch","PlatformRegion","Role","ChampionId","RankTier","RankProvenance","Dimension","DimensionId",
                       "Games","Wins","LaneGames","GoldDiffAt15Sum","XpDiffAt15Sum","CsDiffAt15Sum","UpdatedAtUtc")
                    SELECT @version,d."Patch",d."PlatformRegion",d."Role",d."ChampionId",d."RankTier",d."RankProvenance",d."Dimension",d."DimensionId",
                           COALESCE(s."Games",0)+d."Games",COALESCE(s."Wins",0)+d."Wins",COALESCE(s."LaneGames",0)+d."LaneGames",
                           COALESCE(s."GoldDiffAt15Sum",0)+d."GoldDiffAt15Sum",COALESCE(s."XpDiffAt15Sum",0)+d."XpDiffAt15Sum",COALESCE(s."CsDiffAt15Sum",0)+d."CsDiffAt15Sum",@now
                    FROM jsonb_to_recordset(@deltas) AS d("Patch" text,"PlatformRegion" text,"Role" text,"ChampionId" integer,
                         "RankTier" text,"RankProvenance" integer,"Dimension" integer,"DimensionId" integer,"Games" bigint,"Wins" bigint,
                         "LaneGames" bigint,"GoldDiffAt15Sum" bigint,"XpDiffAt15Sum" bigint,"CsDiffAt15Sum" bigint)
                    LEFT JOIN historical."ResearchStats" s ON s."SchemaVersion"=@version AND s."Patch"=d."Patch" AND s."PlatformRegion"=d."PlatformRegion" AND s."Role"=d."Role"
                        AND s."ChampionId"=d."ChampionId" AND s."RankTier"=d."RankTier" AND s."RankProvenance"=d."RankProvenance" AND s."Dimension"=d."Dimension" AND s."DimensionId"=d."DimensionId"
                    ON CONFLICT ("SchemaVersion","Patch","PlatformRegion","Role","ChampionId","RankTier","RankProvenance","Dimension","DimensionId")
                    DO UPDATE SET "Games"=EXCLUDED."Games", "Wins"=EXCLUDED."Wins",
                       "LaneGames"=EXCLUDED."LaneGames", "GoldDiffAt15Sum"=EXCLUDED."GoldDiffAt15Sum",
                       "XpDiffAt15Sum"=EXCLUDED."XpDiffAt15Sum", "CsDiffAt15Sum"=EXCLUDED."CsDiffAt15Sum",
                       "UpdatedAtUtc"=EXCLUDED."UpdatedAtUtc"
                    """, new object[] {
                        new NpgsqlParameter("version", HistoricalParticipantFact.CurrentSchemaVersion),
                        new NpgsqlParameter("now", now),
                        new NpgsqlParameter("deltas", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(batch) }
                    }, ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO historical."ResearchPublications" ("SchemaVersion","ChampionId","Revision","PublishedRows")
                SELECT {HistoricalParticipantFact.CurrentSchemaVersion}, champion, gen_random_uuid(), 0
                FROM unnest({deltas.Select(d => d.ChampionId).Distinct().Order().ToArray()}) AS champion
                ORDER BY champion
                ON CONFLICT ("SchemaVersion","ChampionId") DO UPDATE SET "Revision"=excluded."Revision"
                """, ct);
            return;
        }

        foreach (var delta in deltas)
        {
            var provenance = (RankObservationProvenance)delta.RankProvenance;
            var dimension = (HistoricalResearchDimension)delta.Dimension;
            var existing = await db.Set<HistoricalResearchStat>().FindAsync([HistoricalParticipantFact.CurrentSchemaVersion, delta.Patch,
                delta.PlatformRegion, delta.Role, delta.ChampionId, delta.RankTier, provenance, dimension, delta.DimensionId], ct);
            if (existing is null)
            {
                existing = new HistoricalResearchStat { Patch = delta.Patch, PlatformRegion = delta.PlatformRegion, Role = delta.Role,
                    ChampionId = delta.ChampionId, RankTier = delta.RankTier, RankProvenance = provenance, Dimension = dimension,
                    DimensionId = delta.DimensionId };
                db.Add(existing);
            }
            existing.Games += delta.Games;
            existing.Wins += delta.Wins;
            existing.LaneGames += delta.LaneGames;
            existing.GoldDiffAt15Sum += delta.GoldDiffAt15Sum;
            existing.XpDiffAt15Sum += delta.XpDiffAt15Sum;
            existing.CsDiffAt15Sum += delta.CsDiffAt15Sum;
            existing.UpdatedAtUtc = now;
            if (existing.Games < 0 || existing.Wins < 0 || existing.Wins > existing.Games || existing.LaneGames < 0 || existing.LaneGames > existing.Games)
                throw new InvalidDataException("Historical aggregate no longer agrees with the committed fact ledger.");
        }
    }

    private static async Task AccumulateCoverageAsync(TranscendenceContext db, IEnumerable<HistoricalParticipantFact> previous,
        IEnumerable<HistoricalParticipantFact> replacement, CancellationToken ct)
    {
        var deltas = previous.Select(f => (Fact: f, Sign: -1L)).Concat(replacement.Select(f => (Fact: f, Sign: 1L)))
            .GroupBy(x => new { x.Fact.Patch, x.Fact.PlatformRegion, x.Fact.Role, RankTier = x.Fact.RankTier ?? "", x.Fact.RankProvenance })
            .Select(g => new { g.Key.Patch, g.Key.PlatformRegion, g.Key.Role, g.Key.RankTier, RankProvenance = (int)g.Key.RankProvenance, Games = g.Sum(x => x.Sign) })
            .Where(x => x.Games != 0).ToArray();
        if (deltas.Length == 0) return;
        var now = DateTime.UtcNow;
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO historical."CoverageStats" AS current ("SchemaVersion","Patch","PlatformRegion","Role","RankTier","RankProvenance","Games","UpdatedAtUtc")
                SELECT @version,d."Patch",d."PlatformRegion",d."Role",d."RankTier",d."RankProvenance",COALESCE(s."Games",0)+d."Games",@now
                FROM jsonb_to_recordset(@deltas) AS d("Patch" text,"PlatformRegion" text,"Role" text,"RankTier" text,"RankProvenance" integer,"Games" bigint)
                LEFT JOIN historical."CoverageStats" s ON s."SchemaVersion"=@version AND s."Patch"=d."Patch" AND s."PlatformRegion"=d."PlatformRegion" AND s."Role"=d."Role" AND s."RankTier"=d."RankTier" AND s."RankProvenance"=d."RankProvenance"
                ON CONFLICT ("SchemaVersion","Patch","PlatformRegion","RankTier","Role","RankProvenance")
                DO UPDATE SET "Games"=EXCLUDED."Games", "UpdatedAtUtc"=EXCLUDED."UpdatedAtUtc"
                """, new object[] { new NpgsqlParameter("version", HistoricalParticipantFact.CurrentSchemaVersion), new NpgsqlParameter("now", now),
                    new NpgsqlParameter("deltas", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(deltas) } }, ct);
            return;
        }
        foreach (var delta in deltas)
        {
            var provenance = (RankObservationProvenance)delta.RankProvenance;
            var row = await db.Set<HistoricalCoverageStat>().FindAsync([HistoricalParticipantFact.CurrentSchemaVersion, delta.Patch,
                delta.PlatformRegion, delta.RankTier, delta.Role, provenance], ct);
            if (row is null)
            {
                row = new HistoricalCoverageStat { Patch = delta.Patch, PlatformRegion = delta.PlatformRegion, Role = delta.Role,
                    RankTier = delta.RankTier, RankProvenance = provenance };
                db.Add(row);
            }
            row.Games += delta.Games;
            row.UpdatedAtUtc = now;
            if (row.Games < 0) throw new InvalidDataException("Historical rank-role coverage differs from the fact ledger.");
        }
    }
}
