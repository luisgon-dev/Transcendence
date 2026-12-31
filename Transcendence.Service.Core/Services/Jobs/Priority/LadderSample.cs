using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Jobs.Priority;

/// <summary>Spend existing discovery slots on the least represented parts of the Emerald+ sample.</summary>
internal readonly record struct LadderSample(int Slots, double EmeraldShare)
{
    public static async Task<LadderSample> ReadAsync(
        TranscendenceContext db, string patch, string? region, int budget, int baselinePercent, CancellationToken ct)
    {
        if (baselinePercent <= 0 || budget <= 0) return default;

        var tiers = RankTierCatalog.ResolveScopeTiers(RankTierCatalog.EmeraldPlusScope)!.ToArray();
        var counts = db.ChampionRoleTierStats.AsNoTracking()
            .Where(row => row.Patch == patch && row.QueueFamily == QueueCatalog.QueueFamilyRankedSoloDuo &&
                          tiers.Contains(row.RankTier));
        if (region != null) counts = counts.Where(row => row.PlatformRegion == region);
        var games = await counts.GroupBy(row => row.RankTier)
            .Select(group => new { Tier = group.Key, Games = group.Sum(row => (long)row.Games) })
            .ToDictionaryAsync(x => x.Tier, x => x.Games, ct);
        return Allocate(budget, baselinePercent, games.GetValueOrDefault("EMERALD"),
            games.GetValueOrDefault("DIAMOND"), games.Values.Sum(), Random.Shared.NextDouble());
    }

    internal static LadderSample Allocate(int budget, int baselinePercent, long emerald, long diamond,
        long total, double roll)
    {
        if (baselinePercent <= 0 || budget <= 0) return default;

        // Each tier has a collection goal, never a weight applied to published outcomes.
        // For a fresh patch use the baseline until the first breakdown is available.
        var baseline = Math.Clamp(baselinePercent, 0, 50) / 100d;
        var emeraldGap = total > 0 ? Math.Max(0, 0.25 - (double)emerald / total) : 0;
        var diamondGap = total > 0 ? Math.Max(0, 0.25 - (double)diamond / total) : 0;
        var gap = emeraldGap + diamondGap;
        var fraction = Math.Min(0.75, baseline + gap);
        // Randomized rounding avoids phase-locking one-slot runs to the dispatcher's cadence.
        var slots = (int)Math.Floor(budget * fraction + roll);
        return new LadderSample(slots, gap > 0 ? emeraldGap / gap : 0.5);
    }

    public List<T> Prioritize<T>(IReadOnlyList<T> candidates, Func<T, string?> tier, int limit)
    {
        if (Slots <= 0) return candidates.Take(limit).ToList();

        var emerald = new Queue<T>(candidates.Where(c => tier(c) == "EMERALD"));
        var diamond = new Queue<T>(candidates.Where(c => tier(c) == "DIAMOND"));
        var sample = new List<T>();
        var phase = Random.Shared.NextDouble();
        while (sample.Count < Slots && (emerald.Count > 0 || diamond.Count > 0))
        {
            phase += EmeraldShare;
            var preferEmerald = phase >= 1;
            if (preferEmerald) phase -= 1;
            var queue = preferEmerald ? emerald : diamond;
            if (queue.Count == 0) queue = preferEmerald ? diamond : emerald;
            sample.Add(queue.Dequeue());
        }

        // RankCandidates already deduplicated Riot IDs. Preserve its order for all unfilled slots.
        return sample.Concat(candidates).Distinct().Take(limit).ToList();
    }
}
