using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

// Keep both projections translatable so filters, totals and paging use a
// single player-scoped UNION ALL. Only the current page needs team data.
internal sealed class MatchHistorySource
{
    public Guid ParticipantId { get; init; }
    public Guid? LoadoutRevision { get; init; }
    public Guid? MatchEntityId { get; init; }
    public required string MatchId { get; init; }
    public long MatchDate { get; init; }
    public int Duration { get; init; }
    public int QueueId { get; init; }
    public string? QueueType { get; init; }
    public string? QueueFamily { get; init; }
    public string? Patch { get; init; }
    public bool Win { get; init; }
    public int ChampionId { get; init; }
    public string? TeamPosition { get; init; }
    public int Kills { get; init; }
    public int Deaths { get; init; }
    public int Assists { get; init; }
    public int VisionScore { get; init; }
    public int TotalDamageDealtToChampions { get; init; }
    public int TotalMinionsKilled { get; init; }
    public int NeutralMinionsKilled { get; init; }
    public int SummonerSpell1Id { get; init; }
    public int SummonerSpell2Id { get; init; }
    public bool EarlyEnd { get; init; }

    public static IQueryable<MatchHistorySource> For(TranscendenceContext db, Guid summonerId)
    {
        var retained = db.MatchParticipants.AsNoTracking().FromSuccessfulMatches()
            .Where(p => p.SummonerId == summonerId);
        // Resolve overlap before applying filters. A stale copy with a different
        // role, queue or champion must never reappear under that other filter.
        var summaries = db.SummonerMatchFacts.AsNoTracking()
            .Where(f => f.SummonerId == summonerId && f.MatchId != "" &&
                        !retained.Any(p => p.Match.MatchId == f.MatchId));
        return retained.Select(p => new MatchHistorySource
        {
            ParticipantId = p.Id, LoadoutRevision = p.LoadoutRevision, MatchEntityId = p.MatchId,
            MatchId = p.Match.MatchId, MatchDate = p.Match.MatchDate, Duration = p.Match.Duration,
            QueueId = p.Match.QueueId, QueueType = p.Match.QueueType, QueueFamily = p.Match.QueueFamily,
            Patch = p.Match.Patch, Win = p.Win, ChampionId = p.ChampionId, TeamPosition = p.TeamPosition,
            Kills = p.Kills, Deaths = p.Deaths, Assists = p.Assists, VisionScore = p.VisionScore,
            TotalDamageDealtToChampions = p.TotalDamageDealtToChampions,
            TotalMinionsKilled = p.TotalMinionsKilled, NeutralMinionsKilled = p.NeutralMinionsKilled,
            SummonerSpell1Id = p.SummonerSpell1Id, SummonerSpell2Id = p.SummonerSpell2Id,
            EarlyEnd = p.GameEndedInEarlySurrender == true
        }).Concat(summaries.Select(f => new MatchHistorySource
        {
            ParticipantId = f.Id, LoadoutRevision = null, MatchEntityId = null,
            MatchId = f.MatchId, MatchDate = f.MatchDate, Duration = f.DurationSeconds,
            QueueId = f.QueueId, QueueType = f.QueueType, QueueFamily = f.QueueFamily,
            Patch = f.Patch, Win = f.Win, ChampionId = f.ChampionId, TeamPosition = f.TeamPosition,
            Kills = f.Kills, Deaths = f.Deaths, Assists = f.Assists, VisionScore = f.VisionScore,
            TotalDamageDealtToChampions = f.TotalDamageDealtToChampions,
            TotalMinionsKilled = f.TotalMinionsKilled, NeutralMinionsKilled = f.NeutralMinionsKilled,
            SummonerSpell1Id = f.SummonerSpell1Id, SummonerSpell2Id = f.SummonerSpell2Id,
            EarlyEnd = f.GameEndedInEarlySurrender == true
        }));
    }
}
