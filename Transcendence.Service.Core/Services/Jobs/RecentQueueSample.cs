using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Services.Jobs;

internal static class RecentQueueSample
{
    public const int MaxMatches = 3;
    public const int PageSize = 20;

    // Read each local pool at most once, and only if the previous listing left
    // capacity. Keep an independent ladder draw so one group of friends cannot
    // become the only source of matches for a small queue.
    internal static async IAsyncEnumerable<(string Player, string Source)> PlayersAsync(
        TranscendenceContext db, string platform, string patch, int queueId, string scheduled,
        DateTime since, bool participantFirst, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsSupported(queueId)) yield break;
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (!participantFirst)
        {
            used.Add(scheduled);
            yield return (scheduled, "ladder");
        }

        var participants = await FindParticipantsAsync(db, platform, patch, queueId, ct);
        foreach (var player in participants.Shuffle())
        {
            if (!used.Add(player)) continue;
            yield return (player, "participant");
            if (used.Count >= 2) break;
        }

        if (used.Count == 0)
        {
            used.Add(scheduled);
            yield return (scheduled, "ladder");
        }
        var local = await FindLocalAsync(db, platform, queueId, used, since, ct);
        foreach (var player in local)
        {
            if (used.Add(player)) yield return (player, "region");
            if (used.Count >= MaxMatches) yield break;
        }
    }

    // Some secondary queues have little overlap with the ranked ladder. Split discovery
    // between fresh ladder seeds and players already observed in this exact mode. Group
    // by account before drawing so one frequent player doesn't have multiple tickets.
    internal static async Task<List<string>> FindParticipantsAsync(TranscendenceContext db,
        string platform, string patch, int queueId, CancellationToken ct)
    {
        if (!IsSupported(queueId)) return [];
        var recent = db.Matches.AsNoTracking()
            .Where(m => m.PlatformRegion == platform && m.Patch == patch && m.QueueId == queueId &&
                        m.Status == FetchStatus.Success && m.Duration >= 300 && m.EndOfGameResult == "GameComplete")
            .OrderByDescending(m => m.MatchDate).ThenBy(m => m.Id)
            .Take(64);
        return await recent.SelectMany(m => m.Participants)
            .Where(p => p.GameEndedInEarlySurrender != true && p.ChampionId > 0 &&
                        p.Puuid != null && p.Puuid.Trim() != "")
            .Select(p => p.Puuid!)
            .Distinct()
            .ToListAsync(ct);
    }

    // Sample the region's recent accounts, including players outside the ranked maintenance
    // ladder. Bound the indexed account read before consulting any Flex standings.
    internal static async Task<List<string>> FindLocalAsync(TranscendenceContext db, string platform, int queueId,
        IReadOnlySet<string> excluded, DateTime since, CancellationToken ct)
    {
        if (!IsSupported(queueId)) return [];
        var recent = await db.Summoners.AsNoTracking()
            .Where(s => s.PlatformRegion == platform && s.UpdatedAt >= since)
            .OrderByDescending(s => s.UpdatedAt).Take(128)
            .Select(s => new { s.Id, s.Puuid }).ToListAsync(ct);
        var eligible = recent.Where(s => !string.IsNullOrWhiteSpace(s.Puuid) && !excluded.Contains(s.Puuid)).ToList();
        if (eligible.Count == 0) return [];
        if (queueId == QueueCatalog.RankedFlexQueueId)
        {
            var ids = eligible.Select(s => s.Id).ToArray();
            var known = await db.Ranks.AsNoTracking().InRankedLadder(true)
                .Where(r => ids.Contains(r.SummonerId) && r.UpdatedAt >= since)
                .Select(r => r.SummonerId).ToHashSetAsync(ct);
            return eligible.Shuffle().OrderByDescending(s => known.Contains(s.Id)).Select(s => s.Puuid).ToList();
        }

        return eligible.Shuffle().Select(s => s.Puuid).ToList();
    }

    // Keep the match id page and detail budget fixed even when a patch lasts several weeks.
    public static long WindowStart(long patchStart, DateTimeOffset now) =>
        Math.Max(patchStart, now.AddDays(-28).ToUnixTimeSeconds());

    // Give each mode the same chance regardless of how many queue IDs it has. Store the chosen
    // ID on the job, so a retry reads the same queue. Never issue an unfiltered match list.
    public static int PickQueueId() => Random.Shared.Next(4) switch
    {
        0 => QueueCatalog.RankedFlexQueueId,
        1 => 450,
        2 => QueueCatalog.AramMayhemQueueId,
        _ => Random.Shared.Next(2) == 0 ? 1700 : 1710
    };

    public static bool IsSupported(int id) => id is QueueCatalog.RankedFlexQueueId or 450 or QueueCatalog.AramMayhemQueueId or 1700 or 1710;
}
