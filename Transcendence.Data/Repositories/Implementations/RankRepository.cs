using Microsoft.EntityFrameworkCore;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Repositories.Interfaces;

namespace Transcendence.Data.Repositories.Implementations;

public class RankRepository(TranscendenceContext context) : IRankRepository
{
    public async Task AddOrUpdateRank(Summoner summoner, List<Rank> newRanks,
        CancellationToken cancellationToken = default)
    {
        if (newRanks == null || newRanks.Count == 0) return; // No ranks to add or update

        // Load existing ranks for this summoner once
        var existingRanks = await context.Ranks
            .Where(r => r.SummonerId == summoner.Id)
            .Include(r => r.Summoner)
            .ToListAsync(cancellationToken);

        foreach (var incoming in newRanks)
        {
            var existing = existingRanks.FirstOrDefault(r => r.QueueType == incoming.QueueType);

            var changed = existing == null || existing.Tier != incoming.Tier ||
                          existing.RankNumber != incoming.RankNumber ||
                          existing.LeaguePoints != incoming.LeaguePoints ||
                          existing.Wins != incoming.Wins || existing.Losses != incoming.Losses;
            var observedAt = incoming.UpdatedAt.Kind == DateTimeKind.Utc && incoming.UpdatedAt > DateTime.UnixEpoch && incoming.UpdatedAt <= DateTime.UtcNow
                ? incoming.UpdatedAt : DateTime.UtcNow;
            var queue = incoming.QueueType.Trim().ToUpperInvariant();
            var tier = incoming.Tier.Trim().ToUpperInvariant();
            if (queue == "RANKED_SOLO_5X5" && tier.Length is > 0 and <= 16)
            {
                var cutoff = observedAt.AddHours(-6);
                var local = context.Set<ObservedRankFact>().Local.Where(x => x.SummonerId == summoner.Id && x.QueueType == queue &&
                        x.ObservedAtUtc >= cutoff && x.ObservedAtUtc <= observedAt)
                    .OrderByDescending(x => x.ObservedAtUtc).FirstOrDefault();
                var stored = await context.Set<ObservedRankFact>().AsNoTracking().Where(x => x.SummonerId == summoner.Id &&
                        x.QueueType == queue && x.ObservedAtUtc >= cutoff && x.ObservedAtUtc <= observedAt)
                    .OrderByDescending(x => x.ObservedAtUtc).FirstOrDefaultAsync(cancellationToken);
                var latest = local is null || stored?.ObservedAtUtc > local.ObservedAtUtc ? stored : local;
                if (latest is null || latest.Tier != tier || latest.Division != incoming.RankNumber || latest.LeaguePoints != incoming.LeaguePoints ||
                    latest.Wins != incoming.Wins || latest.Losses != incoming.Losses)
                {
                    context.Set<ObservedRankFact>().Add(new ObservedRankFact
                    {
                        Id = Guid.NewGuid(), SummonerId = summoner.Id, QueueType = queue, Tier = tier,
                        Division = incoming.RankNumber, LeaguePoints = incoming.LeaguePoints,
                        Wins = incoming.Wins, Losses = incoming.Losses, ObservedAtUtc = observedAt
                    });
                }
            }

            if (existing != null)
            {
                if (changed)
                {
                    // Snapshot the previous state into history unless it is already the latest
                    // snapshot. Only the latest counts: an identical state from an earlier season
                    // is a new point in the history, not a duplicate.
                    var latest = await context.HistoricalRanks.AsNoTracking()
                        .Where(hr =>
                            EF.Property<Guid?>(hr, "SummonerId") == summoner.Id &&
                            hr.QueueType == existing.QueueType)
                        .OrderByDescending(hr => hr.DateRecorded)
                        .FirstOrDefaultAsync(cancellationToken);
                    var hasLatestSnapshot = latest != null &&
                                            latest.Tier == existing.Tier &&
                                            latest.RankNumber == existing.RankNumber &&
                                            latest.LeaguePoints == existing.LeaguePoints &&
                                            latest.Wins == existing.Wins &&
                                            latest.Losses == existing.Losses;

                    if (!hasLatestSnapshot)
                        await context.HistoricalRanks.AddAsync(new HistoricalRank
                        {
                            QueueType = existing.QueueType,
                            Tier = existing.Tier,
                            RankNumber = existing.RankNumber,
                            LeaguePoints = existing.LeaguePoints,
                            Wins = existing.Wins,
                            Losses = existing.Losses,
                            Summoner = existing.Summoner,
                            // Preserve when this state was saved. Its replacement may arrive weeks later.
                            DateRecorded = existing.UpdatedAt > DateTime.UnixEpoch && existing.UpdatedAt <= DateTime.UtcNow
                                ? existing.UpdatedAt
                                : DateTime.UtcNow
                        }, cancellationToken);

                    // Update current values
                    existing.Tier = incoming.Tier;
                    existing.RankNumber = incoming.RankNumber;
                    existing.LeaguePoints = incoming.LeaguePoints;
                    existing.Wins = incoming.Wins;
                    existing.Losses = incoming.Losses;
                    // Stamped after the summoner's own UpdatedAt, so "rank moved since the last match
                    // sync" reads as Rank.UpdatedAt > Summoner.UpdatedAt (see ChampionAnalyticsIngestionJob).
                    existing.UpdatedAt = DateTime.UtcNow;
                }
            }
            else
            {
                // Attach to summoner and add as new current rank
                incoming.UpdatedAt = DateTime.UtcNow;
                incoming.Summoner = summoner;
                await context.Ranks.AddAsync(incoming, cancellationToken);
            }
        }
    }
}
