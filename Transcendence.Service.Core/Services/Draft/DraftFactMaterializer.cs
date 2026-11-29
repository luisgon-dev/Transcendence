using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;

namespace Transcendence.Service.Core.Services.Draft;
public static class DraftFactMaterializer
{
    public const string UnobservedRank = "UNOBSERVED";

    public static async Task AccumulateAsync(
        TranscendenceContext db,
        IReadOnlyCollection<HistoricalParticipantFact> previousFacts,
        IReadOnlyCollection<HistoricalParticipantFact> replacementFacts,
        CancellationToken ct)
    {
        var (champions, pairs) = ComputeDeltas(previousFacts, replacementFacts);
        if (db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            if (db.Database.CurrentTransaction == null)
                throw new InvalidOperationException("Draft evidence must share the historical fact transaction.");
            if (champions.Count > 0)
            {
                var json = JsonSerializer.Serialize(champions);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "DraftChampionRoleStats"
                      ("SchemaVersion","Patch","Region","RankTier","ChampionId","Role","Games","Wins",
                       "PhysicalDamage","MagicDamage","TrueDamage","DamageGames")
                    SELECT d."SchemaVersion",d."Patch",d."Region",d."RankTier",d."ChampionId",d."Role",
                      coalesce(s."Games",0)+d."Games",coalesce(s."Wins",0)+d."Wins",
                      coalesce(s."PhysicalDamage",0)+d."PhysicalDamage",
                      coalesce(s."MagicDamage",0)+d."MagicDamage",coalesce(s."TrueDamage",0)+d."TrueDamage",
                      coalesce(s."DamageGames",0)+d."DamageGames"
                    FROM jsonb_to_recordset(CAST({json} AS jsonb)) AS d(
                      "SchemaVersion" int,"Patch" text,"Region" text,"RankTier" text,"ChampionId" int,"Role" text,
                      "Games" int,"Wins" int,"PhysicalDamage" bigint,"MagicDamage" bigint,"TrueDamage" bigint,"DamageGames" int)
                    LEFT JOIN "DraftChampionRoleStats" s USING ("SchemaVersion","Patch","Region","RankTier","ChampionId","Role")
                    ON CONFLICT ("SchemaVersion","Patch","Region","RankTier","ChampionId","Role") DO UPDATE SET
                      "Games"=EXCLUDED."Games", "Wins"=EXCLUDED."Wins", "PhysicalDamage"=EXCLUDED."PhysicalDamage",
                      "MagicDamage"=EXCLUDED."MagicDamage", "TrueDamage"=EXCLUDED."TrueDamage", "DamageGames"=EXCLUDED."DamageGames"
                    """, ct);
            }
            if (pairs.Count > 0)
            {
                var json = JsonSerializer.Serialize(pairs);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "DraftPairStats"
                      ("SchemaVersion","Patch","RankTier","ChampionId","Role","PartnerChampionId","PartnerRole","PairType","Games","Wins")
                    SELECT d."SchemaVersion",d."Patch",d."RankTier",d."ChampionId",d."Role",
                      d."PartnerChampionId",d."PartnerRole",d."PairType",
                      coalesce(s."Games",0)+d."Games",coalesce(s."Wins",0)+d."Wins"
                    FROM jsonb_to_recordset(CAST({json} AS jsonb)) AS d(
                      "SchemaVersion" int,"Patch" text,"RankTier" text,"ChampionId" int,"Role" text,
                      "PartnerChampionId" int,"PartnerRole" text,"PairType" text,"Games" int,"Wins" int)
                    LEFT JOIN "DraftPairStats" s USING
                      ("SchemaVersion","Patch","RankTier","ChampionId","Role","PartnerChampionId","PartnerRole","PairType")
                    ON CONFLICT ("SchemaVersion","Patch","RankTier","ChampionId","Role","PartnerChampionId","PartnerRole","PairType") DO UPDATE SET
                      "Games"=EXCLUDED."Games", "Wins"=EXCLUDED."Wins"
                    """, ct);
            }
            return;
        }
        foreach (var delta in champions)
        {
            var row = await db.Set<DraftChampionRoleStat>().FindAsync(
                [delta.SchemaVersion, delta.Patch, delta.Region, delta.RankTier, delta.ChampionId, delta.Role], ct);
            if (row == null)
                db.Add(delta);
            else
            {
                row.Games += delta.Games;
                row.Wins += delta.Wins;
                row.PhysicalDamage += delta.PhysicalDamage;
                row.MagicDamage += delta.MagicDamage;
                row.TrueDamage += delta.TrueDamage;
                row.DamageGames += delta.DamageGames;
            }
        }
        foreach (var delta in pairs)
        {
            var row = await db.Set<DraftPairStat>().FindAsync(
                [delta.SchemaVersion, delta.Patch, delta.RankTier, delta.ChampionId, delta.Role,
                    delta.PartnerChampionId, delta.PartnerRole, delta.PairType], ct);
            if (row == null) db.Add(delta);
            else
            {
                row.Games += delta.Games;
                row.Wins += delta.Wins;
            }
        }
    }

    internal static (IReadOnlyList<DraftChampionRoleStat> Champions, IReadOnlyList<DraftPairStat> Pairs) ComputeDeltas(
        IReadOnlyCollection<HistoricalParticipantFact> previous,
        IReadOnlyCollection<HistoricalParticipantFact> replacement)
    {
        var champions = new Dictionary<(int, string, string, string, int, string), DraftChampionRoleStat>();
        var pairs = new Dictionary<(int, string, string, int, string, int, string, string), DraftPairStat>();
        Count(previous, -1);
        Count(replacement, 1);
        return (
            champions.Values.Where(x => x.Games != 0 || x.Wins != 0 || x.PhysicalDamage != 0 ||
                x.MagicDamage != 0 || x.TrueDamage != 0 || x.DamageGames != 0).ToArray(),
            pairs.Values.Where(x => x.Games != 0 || x.Wins != 0).ToArray());

        void Count(IReadOnlyCollection<HistoricalParticipantFact> source, int sign)
        {
            foreach (var group in source.GroupBy(f => (f.SchemaVersion, f.MatchId)))
            {
                var valid = group.Where(f => f.DurationSeconds >= 300 && f.ChampionId > 0 &&
                    DraftRequestValidator.Roles.Contains(f.Role) && f.TeamId is 100 or 200 &&
                    !string.IsNullOrWhiteSpace(f.Patch)).ToArray();
                foreach (var f in valid)
                {
                    var tier = f.RankProvenance == RankObservationProvenance.RecentPreMatch &&
                        f.RankTier != null && RankTierCatalog.AllTiers.Contains(f.RankTier)
                        ? f.RankTier : UnobservedRank;
                    var key = (f.SchemaVersion, f.Patch, f.PlatformRegion, tier, f.ChampionId, f.Role);
                    if (!champions.TryGetValue(key, out var champion))
                        champions[key] = champion = new DraftChampionRoleStat
                        {
                            SchemaVersion = f.SchemaVersion, Patch = f.Patch, Region = f.PlatformRegion,
                            RankTier = tier, ChampionId = f.ChampionId, Role = f.Role
                        };
                    champion.Games += sign;
                    champion.Wins += f.Win ? sign : 0;
                    if (f.PhysicalDamage >= 0 && f.MagicDamage >= 0 && f.TrueDamage >= 0 &&
                        (long)f.PhysicalDamage + f.MagicDamage + f.TrueDamage > 0)
                    {
                        champion.PhysicalDamage += (long)sign * f.PhysicalDamage;
                        champion.MagicDamage += (long)sign * f.MagicDamage;
                        champion.TrueDamage += (long)sign * f.TrueDamage;
                        champion.DamageGames += sign;
                    }
                    if (valid.Count(p => p.TeamId == f.TeamId && p.Role == f.Role) != 1)
                        continue;
                    foreach (var partner in valid.Where(p => p.ParticipantId != f.ParticipantId &&
                                 p.ChampionId != f.ChampionId && p.Patch == f.Patch &&
                                 (p.TeamId == f.TeamId || (p.Role == f.Role && p.TeamId != f.TeamId))))
                    {
                        if (valid.Count(p => p.TeamId == partner.TeamId && p.Role == partner.Role) != 1)
                            continue;
                        if (partner.TeamId == f.TeamId && partner.Role == f.Role) continue;
                        var type = partner.TeamId == f.TeamId ? "ALLY" : "LANE";
                        var pairKey = (f.SchemaVersion, f.Patch, tier, f.ChampionId, f.Role, partner.ChampionId, partner.Role, type);
                        if (!pairs.TryGetValue(pairKey, out var pair))
                            pairs[pairKey] = pair = new DraftPairStat
                            {
                                SchemaVersion = f.SchemaVersion, Patch = f.Patch, RankTier = tier,
                                ChampionId = f.ChampionId, Role = f.Role, PartnerChampionId = partner.ChampionId,
                                PartnerRole = partner.Role, PairType = type
                            };
                        pair.Games += sign;
                        pair.Wins += f.Win ? sign : 0;
                    }
                }
            }
        }
    }
}
