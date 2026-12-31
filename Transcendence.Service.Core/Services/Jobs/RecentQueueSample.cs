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

    // Some secondary queues have little overlap with the ranked ladder. Split discovery
    // between fresh ladder seeds and players already observed in this exact mode. Group
    // by account before drawing so one frequent player doesn't have multiple tickets.
    public static async Task<string?> FindParticipantAsync(TranscendenceContext db,
        string platform, string patch, int queueId, CancellationToken ct)
    {
        if (!IsSupported(queueId)) return null;
        var recent = db.Matches.AsNoTracking()
            .Where(m => m.PlatformRegion == platform && m.Patch == patch && m.QueueId == queueId &&
                        m.Status == FetchStatus.Success && m.EndOfGameResult == "GameComplete")
            .OrderByDescending(m => m.MatchDate).ThenBy(m => m.Id)
            .Take(64);
        var players = await recent.SelectMany(m => m.Participants)
            .Where(p => p.GameEndedInEarlySurrender != true && p.ChampionId > 0 &&
                        p.Puuid != null && p.Puuid.Trim() != "")
            .Select(p => p.Puuid!)
            .Distinct()
            .ToListAsync(ct);
        return players.Count == 0 ? null : players[Random.Shared.Next(players.Count)];
    }

    // Sample the region's recent accounts, including players outside the ranked maintenance
    // ladder. Bound the indexed account read before consulting any Flex standings.
    internal static async Task<string?> FindLocalAsync(TranscendenceContext db, string platform, int queueId,
        string firstPlayer, DateTime since, CancellationToken ct)
    {
        if (!IsSupported(queueId)) return null;
        var recent = await db.Summoners.AsNoTracking()
            .Where(s => s.PlatformRegion == platform && s.UpdatedAt >= since)
            .OrderByDescending(s => s.UpdatedAt).Take(128)
            .Select(s => new { s.Id, s.Puuid }).ToListAsync(ct);
        var eligible = recent.Where(s => !string.IsNullOrWhiteSpace(s.Puuid) && s.Puuid != firstPlayer).ToList();
        if (eligible.Count == 0) return null;
        if (queueId == QueueCatalog.RankedFlexQueueId)
        {
            var ids = eligible.Select(s => s.Id).ToArray();
            var known = await db.Ranks.AsNoTracking().InRankedLadder(true)
                .Where(r => ids.Contains(r.SummonerId) && r.UpdatedAt >= since)
                .Select(r => r.SummonerId).ToHashSetAsync(ct);
            if (known.Count > 0) eligible.RemoveAll(s => !known.Contains(s.Id));
        }

        return eligible[Random.Shared.Next(eligible.Count)].Puuid;
    }

    // Keep the match id page and detail budget fixed even when a patch lasts several weeks.
    public static long WindowStart(long patchStart, DateTimeOffset now) =>
        Math.Max(patchStart, now.AddDays(-28).ToUnixTimeSeconds());

    // Give each mode the same chance regardless of how many queue IDs it has. Store the chosen
    // ID on the job, so a retry reads the same queue. Never issue an unfiltered match list.
    public static int PickQueueId() => Random.Shared.Next(3) switch
    {
        0 => QueueCatalog.RankedFlexQueueId,
        1 => 450,
        _ => Random.Shared.Next(2) == 0 ? 1700 : 1710
    };

    public static bool IsSupported(int id) => id is QueueCatalog.RankedFlexQueueId or 450 or 1700 or 1710;
}
