using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.Service.Core.Queries;

internal static class RankedSoloHistory
{
    public static (IQueryable<SummonerMatchFact> Facts, IQueryable<MatchParticipant> Imports) For(
        TranscendenceContext db, Guid summonerId)
    {
        // A full-history checkpoint owns both positive and negative eligibility decisions.
        // Resolve overlap against every fact before filtering to the desired games.
        var facts = db.SummonerMatchFacts.AsNoTracking().Where(f => f.SummonerId == summonerId);
        var imports = db.MatchParticipants.AsNoTracking().FromCompletedRankedSoloGames()
            .Where(p => p.SummonerId == summonerId && !facts.Any(f => f.MatchId == p.Match.MatchId));
        return (facts.Where(f => f.QueueId == QueueCatalog.RankedSoloDuoQueueId && f.CountsTowardRankedTotal), imports);
    }

    internal static string NormalizeRole(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "SUPPORT" or "UTILITY" => "UTILITY",
        "MID" or "MIDDLE" => "MIDDLE",
        "BOT" or "BOTTOM" => "BOTTOM",
        "TOP" => "TOP",
        "JUNGLE" => "JUNGLE",
        _ => "UNKNOWN"
    };

    // Apply the limit after resolving duplicate IDs and exclusions across the two stores.
    public static async Task<List<RecentSoloGame>> RecentAsync(
        TranscendenceContext db, Guid summonerId, CancellationToken ct)
    {
        var (facts, imports) = For(db, summonerId);
        return await facts.Select(f => new RecentSoloGame
            {
                MatchId = f.MatchId, MatchDate = f.MatchDate, ChampionId = f.ChampionId, Win = f.Win,
                Kills = f.Kills, Deaths = f.Deaths, Assists = f.Assists, Role = f.TeamPosition
            })
            .Concat(imports.Select(p => new RecentSoloGame
            {
                MatchId = p.Match.MatchId, MatchDate = p.Match.MatchDate, ChampionId = p.ChampionId, Win = p.Win,
                Kills = p.Kills, Deaths = p.Deaths, Assists = p.Assists, Role = p.TeamPosition
            }))
            .OrderByDescending(g => g.MatchDate).ThenByDescending(g => g.MatchId)
            .Take(20).ToListAsync(ct);
    }
}

internal sealed class RecentSoloGame
{
    public required string MatchId { get; init; }
    public long MatchDate { get; init; }
    public int ChampionId { get; init; }
    public bool Win { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public int Assists { get; init; }
    public string? Role { get; init; }
}
