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
}
