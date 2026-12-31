using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed partial class ChampionSynergyService
{
    // Use lane-side counts only. A jungle or support snapshot describes a different
    // focal player and rank, so neither adding nor mirroring those games is valid.
    public async Task<ChampionDuoBoard> ReadDuoBoardAsync(string role, AnalyticsPublication publication, CancellationToken ct)
    {
        const string rank = RankTierCatalog.EmeraldPlusScope;
        const string region = AnalyticsRegionCatalog.GlobalRegionCode;
        const string queue = QueueCatalog.QueueFamilyRankedSoloDuo;
        var partnerRole = role switch
        {
            "BOTTOM" => "UTILITY",
            "TOP" or "MIDDLE" => "JUNGLE",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        var eligible = 0;
        var covered = 0;
        var limited = 0;
        ChampionDuoBoard Board(IReadOnlyList<ChampionDuoRow> rows) =>
            new(publication.Selection, publication.ComputedAtUtc, role, partnerRole, rank, region, queue,
                ConfiguredMinimumPairGames, eligible, covered, limited, rows);

        if (publication.Selection.EffectivePatch is not { } patch || publication.ComputedAtUtc is not { } stamp)
            return Board([]);

        var grades = await context.ChampionScopeGradeStats.AsNoTracking()
            .Where(g => g.Patch == patch && g.ComputedAtUtc == stamp && g.QueueFamily == queue &&
                        g.PlatformRegion == region && g.RankScope == rank && (g.Role == role || g.Role == partnerRole) &&
                        g.ChampionId > 0 && g.PrimaryRole == g.Role && !g.IsLowSample && g.PickRate >= TieringOptions.MinimumPickShare &&
                        g.Games > 0 && g.Wins >= 0 && g.Wins <= g.Games)
            .Select(g => new { g.ChampionId, g.Role, g.Games, g.Wins })
            .ToListAsync(ct);
        var partners = grades.Where(g => g.Role == partnerRole).ToDictionary(g => g.ChampionId);
        var lanes = grades.Where(g => g.Role == role).ToDictionary(g =>
            SnapshotKey(CacheKey(g.ChampionId, role, rank, region, queue, patch)));
        eligible = lanes.Count;
        if (eligible == 0 || partners.Count == 0) return Board([]);

        var keys = lanes.Keys.ToArray();
        var snapshots = context.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(s => s.Feature == "synergies" && s.Patch == patch && keys.Contains(s.ScopeKey));
        if (publication.Selection.ActivePatch == patch)
        {
            var cutoff = DateTime.UtcNow.AddHours(-24);
            snapshots = snapshots.Where(s => s.ComputedAtUtc >= cutoff);
        }

        var saved = await snapshots.Select(s => new { s.ScopeKey, s.ComputedAtUtc, s.Payload }).ToListAsync(ct);
        var rows = new List<ChampionDuoRow>();
        foreach (var snapshot in saved)
        {
            var lane = lanes[snapshot.ScopeKey];
            ChampionSynergiesResponse? source;
            try { source = JsonSerializer.Deserialize<ChampionSynergiesResponse>(snapshot.Payload); }
            catch (JsonException) { continue; }

            if (source is not { TotalGames: > 0, BestPartners: not null } ||
                source.ChampionId != lane.ChampionId || source.Role != role || source.RankTier != rank ||
                source.QueueFamily != queue || source.Patch != patch || source.Region != region ||
                source.TotalWins < 0 || source.TotalWins > source.TotalGames) continue;

            var shortlist = source.OtherPartners is null;
            covered++;
            if (shortlist) limited++;
            var championRate = (double)lane.Wins / lane.Games;
            foreach (var group in source.BestPartners.Concat(source.OtherPartners ?? [])
                         .Where(p => p != null && p.PartnerRole == partnerRole).GroupBy(p => p.PartnerChampionId))
            {
                if (group.Key == lane.ChampionId || !partners.TryGetValue(group.Key, out var partner) || group.Count() != 1)
                    continue;
                var pair = group.First();
                if (pair.Games < ConfiguredMinimumPairGames || pair.Wins < 0 || pair.Wins > pair.Games ||
                    pair.Wins > source.TotalWins || pair.Games - pair.Wins > source.TotalGames - source.TotalWins)
                    continue;

                var partnerRate = (double)partner.Wins / partner.Games;
                var rate = (double)pair.Wins / pair.Games;
                rows.Add(new(lane.ChampionId, partner.ChampionId, pair.Games, pair.Wins, rate, championRate,
                    partnerRate, rate - (championRate + partnerRate) / 2, (double)pair.Games / source.TotalGames,
                    shortlist, snapshot.ComputedAtUtc));
            }
        }

        return Board(rows.OrderByDescending(r => AnalyticsScopeMath.ComputeWilsonLowerBound(r.Wins, r.Games)
                                                - (r.ChampionWinRate + r.PartnerWinRate) / 2)
            .ThenByDescending(r => r.Games).ThenBy(r => r.ChampionId).ThenBy(r => r.PartnerChampionId).ToArray());
    }
}
