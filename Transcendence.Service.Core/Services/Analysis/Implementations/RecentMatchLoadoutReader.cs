using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

// Raw source rows only: rune metadata continues to be resolved against the page's patches.
// Public records allow the distributed cache serializer to round-trip the same payload as L1.
public sealed record RecentParticipantLoadout(RecentLoadoutItem[] Items, RecentLoadoutRune[] Runes);
public sealed record RecentLoadoutItem(int SlotIndex, int ItemId, string PatchVersion);
public sealed record RecentLoadoutRune(int RuneId, string PatchVersion, RuneSelectionTree SelectionTree,
    int SelectionIndex, int StyleId);

internal static class RecentMatchLoadoutReader
{
    // Pages for a summoner share participants. Fixed stripes coalesce overlapping page/filter
    // misses in this process without an unbounded lock dictionary or concurrent DbContext use.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 1024).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static readonly Meter Meter = new("Transcendence.RecentMatchLoadouts");
    private static readonly Counter<long> Participants = Meter.CreateCounter<long>("recent_match_loadout_participants");
    private static readonly Counter<long> BatchReads = Meter.CreateCounter<long>("recent_match_loadout_batch_reads");
    private static readonly HybridCacheEntryOptions Options = new()
    {
        Expiration = TimeSpan.FromHours(1), LocalCacheExpiration = TimeSpan.FromMinutes(10)
    };
    private static readonly HybridCacheEntryOptions LookupOptions = new()
    {
        Expiration = Options.Expiration, LocalCacheExpiration = Options.LocalCacheExpiration,
        Flags = HybridCacheEntryFlags.DisableUnderlyingData
    };

    public static async Task<Dictionary<Guid, RecentParticipantLoadout>> LoadAsync(
        TranscendenceContext db, HybridCache cache, ILogger logger, Guid summonerId,
        IReadOnlyDictionary<Guid, Guid?> revisions, CancellationToken ct)
    {
        if (revisions.Count == 0) return [];
        var gate = Gates[(int)((uint)summonerId.GetHashCode() % (uint)Gates.Length)];
        await gate.WaitAsync(ct);
        try
        {
            var results = new Dictionary<Guid, RecentParticipantLoadout>();
            // Cache I/O may run concurrently; database queries below always run sequentially.
            var lookups = await Task.WhenAll(revisions.Select(async entry =>
            {
                try
                {
                    var value = await cache.GetOrCreateAsync<RecentParticipantLoadout?>(Key(entry.Key, entry.Value),
                        _ => ValueTask.FromResult<RecentParticipantLoadout?>(null), LookupOptions, cancellationToken: ct);
                    return (entry.Key, Value: value, Error: (Exception?)null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (entry.Key, Value: (RecentParticipantLoadout?)null, Error: (Exception?)ex);
                }
            }));
            var errors = lookups.Where(value => value.Error != null).ToList();
            if (errors.Count > 0)
            {
                logger.LogWarning(errors[0].Error, "Recent-match loadout cache lookup failed for {ParticipantCount} participants; reading source rows.", errors.Count);
                Participants.Add(errors.Count, new KeyValuePair<string, object?>("outcome", "cache_error"));
            }
            foreach (var (id, value, _) in lookups)
                if (value != null) results[id] = value;
            var missing = revisions.Keys.Where(id => !results.ContainsKey(id)).ToList();
            Participants.Add(results.Count, new KeyValuePair<string, object?>("outcome", "hit"));
            Participants.Add(missing.Count, new KeyValuePair<string, object?>("outcome", "miss"));
            if (missing.Count == 0) return results;

            // IDs were selected through the authorized, filtered participant page. Bypass only
            // redundant child filters, exactly as the original recent-match batch queries did.
            BatchReads.Add(1);
            var items = await db.MatchParticipantItems.IgnoreQueryFilters().AsNoTracking()
                .Where(i => missing.Contains(i.MatchParticipantId))
                .OrderBy(i => i.MatchParticipantId).ThenBy(i => i.SlotIndex)
                .Select(i => new { i.MatchParticipantId, Value = new RecentLoadoutItem(i.SlotIndex, i.ItemId, i.PatchVersion) })
                .ToListAsync(ct);
            var runes = await db.MatchParticipantRunes.IgnoreQueryFilters().AsNoTracking()
                .Where(r => missing.Contains(r.MatchParticipantId))
                .Select(r => new { r.MatchParticipantId, Value = new RecentLoadoutRune(r.RuneId, r.PatchVersion,
                    r.SelectionTree, r.SelectionIndex, r.StyleId) }).ToListAsync(ct);
            var itemsById = items.ToLookup(i => i.MatchParticipantId, i => i.Value);
            var runesById = runes.ToLookup(r => r.MatchParticipantId, r => r.Value);
            foreach (var id in missing)
                results[id] = new RecentParticipantLoadout(itemsById[id].ToArray(), runesById[id].ToArray());
            // Cache empty rows too. A later insert advances the revision, so no negative
            // entry masks fresh data. Failed reads above never publish a partial loadout.
            var writeErrors = await Task.WhenAll(missing.Select(async id =>
            {
                try
                {
                    await cache.SetAsync(Key(id, revisions[id]), results[id], Options, cancellationToken: ct);
                    return (Exception?)null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return ex; }
            }));
            if (writeErrors.FirstOrDefault(ex => ex != null) is { } writeError)
                logger.LogWarning(writeError, "Recent-match loadout cache write failed; returning source rows.");
            return results;
        }
        finally { gate.Release(); }
    }

    private static string Key(Guid id, Guid? revision) => $"match:recent-loadout:v1:{id:N}:{revision?.ToString("N") ?? "legacy"}";
}
