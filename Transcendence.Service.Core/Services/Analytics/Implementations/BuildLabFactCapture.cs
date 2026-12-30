using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Data.Models.LoL.Analytics;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed record ParticipantDecision(int ChampionId, string Role, int Opponent, long PrefixHash, BuildLabFamily Family,
    short Stage, string ActionKey, short GoldBucket, bool Win, long TimingSeconds, bool Narrow);

internal sealed record MatchDecisions(string Region, List<ParticipantDecision> Decisions);

internal static class BuildLabFactCapture
{
    private static readonly HashSet<string> Roles =
        new(["TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"], StringComparer.Ordinal);

    internal static async Task<Dictionary<Guid, MatchDecisions>> ReadAsync(TranscendenceContext context,
        List<Guid> matchIds, IReadOnlyDictionary<int, int> prices, Dictionary<OpeningBuyRejection, int> rejected, CancellationToken ct)
    {
        var participants = await context.MatchParticipants.IgnoreQueryFilters().AsNoTracking()
            .Where(participant => matchIds.Contains(participant.MatchId))
            .OrderBy(participant => participant.MatchId).ThenBy(participant => participant.ParticipantId)
            .Select(participant => new ParticipantRow(
                participant.Id,
                participant.MatchId,
                participant.ParticipantId,
                participant.TeamId,
                participant.ChampionId,
                (participant.TeamPosition ?? "").ToUpper(),
                participant.Win,
                participant.SummonerSpell1Id,
                participant.SummonerSpell2Id,
                participant.GameEndedInEarlySurrender ?? false,
                participant.Match.PlatformRegion ?? ""))
            .ToListAsync(ct);
        var events = (await context.MatchParticipantItemEvents.IgnoreQueryFilters().AsNoTracking()
                .Where(itemEvent => matchIds.Contains(itemEvent.MatchId))
                .Select(itemEvent => new
                {
                    itemEvent.MatchId,
                    itemEvent.ParticipantId,
                    Event = new BuildLabItemEvent(
                        itemEvent.EventIndex,
                        itemEvent.EventType,
                        itemEvent.TimestampMs,
                        itemEvent.ItemId,
                        itemEvent.BeforeId,
                        itemEvent.AfterId,
                        itemEvent.BuildCategory)
                })
                .ToListAsync(ct))
            .ToLookup(row => (row.MatchId, row.ParticipantId), row => row.Event);
        var ids = matchIds.ToArray();
        var goldByTeam = await context.Database.SqlQuery<TeamGold>($"""
            WITH roster AS MATERIALIZED (
                SELECT "MatchId","ParticipantId","TeamId" FROM "MatchParticipants" WHERE "MatchId"=ANY({ids}))
            SELECT f."MatchId", p."TeamId", f."MinuteMark", sum(f."Gold")::integer AS "Gold"
            FROM "MatchParticipantTimelineSnapshots" f JOIN roster p
                ON p."MatchId"=f."MatchId" AND p."ParticipantId"=f."ParticipantId"
            WHERE f."MatchId"=ANY({ids})
            GROUP BY f."MatchId", p."TeamId", f."MinuteMark"
            """).ToListAsync(ct);
        var teamGold = goldByTeam.ToDictionary(f => (f.MatchId, f.TeamId, f.MinuteMark), f => f.Gold);
        var participantIds = participants.Select(participant => participant.Id).ToList();
        var skills = (await context.MatchParticipantSkillOrders.AsNoTracking()
                .Where(order => matchIds.Contains(order.MatchId))
                .Select(order => new { order.MatchId, order.ParticipantId, order.Sequence, order.MaxOrder, order.FirstThree })
                .ToListAsync(ct))
            .ToDictionary(order => (order.MatchId, order.ParticipantId));
        var runes = (await context.MatchParticipantRunes.IgnoreQueryFilters().AsNoTracking()
                .Where(rune => participantIds.Contains(rune.MatchParticipantId))
                .Select(rune => new
                {
                    rune.MatchParticipantId,
                    Rune = new BuildLabRune(rune.SelectionTree, rune.SelectionIndex, rune.RuneId)
                })
                .ToListAsync(ct))
            .ToLookup(row => row.MatchParticipantId, row => row.Rune);

        var facts = matchIds.ToDictionary(id => id, _ => new MatchDecisions("", []));
        foreach (var match in participants.GroupBy(participant => participant.MatchId))
        {
            ct.ThrowIfCancellationRequested();
            var fact = new MatchDecisions(match.First().Region, []);
            facts[match.Key] = fact;
            if (match.Any(participant => participant.EarlySurrender))
                continue;
            foreach (var participant in match)
            {
                if (!Roles.Contains(participant.Role))
                    continue;
                var opponent = match.FirstOrDefault(other =>
                    other.TeamId != participant.TeamId && other.Role == participant.Role)?.ChampionId ?? 0;

                var itemEvents = events[(participant.MatchId, participant.ParticipantId)].ToList();
                var opening = BuildLabDecisions.OpeningBuy(itemEvents, prices);
                if (opening.Rejection is OpeningBuyRejection.OverBudget or OpeningBuyRejection.UnknownPrice)
                    rejected[opening.Rejection] = rejected.GetValueOrDefault(opening.Rejection) + 1;
                var skill = skills.TryGetValue((participant.MatchId, participant.ParticipantId), out var row)
                    ? TimelineBuildParser.ReadSkillOrder(participant.ChampionId, row.Sequence, row.FirstThree, row.MaxOrder) : null;
                var decisions = (opening.Decision is { } start ? [start] : Array.Empty<BuildLabDecision>())
                    .Concat(BuildLabDecisions.Items(itemEvents))
                    .Concat(BuildLabDecisions.Runes(runes[participant.Id]))
                    .Concat(BuildLabDecisions.Spells(participant.Spell1Id, participant.Spell2Id))
                    .Concat(skill != null
                        ? BuildLabDecisions.Skills(skill.MaxOrder, skill.FirstThree)
                        : []);
                foreach (var decision in decisions)
                {
                    var bucket = decision.TimestampMs is { } timestamp and > 0
                        ? BuildLabDecisions.GoldBucket(TeamGoldDifference(teamGold, participant, timestamp))
                        : BuildLabDecisions.NeutralGoldBucket;
                    var timingSeconds = (decision.TimestampMs ?? 0) / 1000;
                    fact.Decisions.Add(new ParticipantDecision(participant.ChampionId, participant.Role, opponent,
                        BuildLabPath.Hash(decision.Prefix), decision.Family, decision.Stage, decision.ActionKey, bucket,
                        participant.Win, timingSeconds, BuildLabDecisions.CountsInNarrowScopes(decision)));
                }
            }
        }

        return facts;
    }

    private static int? TeamGoldDifference(
        IReadOnlyDictionary<(Guid MatchId, int TeamId, int Minute), int> teamGold,
        ParticipantRow participant,
        int timestampMs)
    {
        var minute = timestampMs / 60_000;
        var enemyTeam = participant.TeamId == 100 ? 200 : 100;
        return teamGold.TryGetValue((participant.MatchId, participant.TeamId, minute), out var own) &&
               teamGold.TryGetValue((participant.MatchId, enemyTeam, minute), out var enemy)
            ? own - enemy
            : null;
    }

    private sealed record TeamGold(Guid MatchId, int TeamId, int MinuteMark, int Gold);

    private sealed record ParticipantRow(
        Guid Id,
        Guid MatchId,
        int ParticipantId,
        int TeamId,
        int ChampionId,
        string Role,
        bool Win,
        int Spell1Id,
        int Spell2Id,
        bool EarlySurrender,
        string Region);
}
