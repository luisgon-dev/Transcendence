using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analysis.Models;

namespace Transcendence.Service.Core.Services.Analysis.Implementations;

public partial class SummonerStatsService
{
    private const int RecapGameLimit = 5000;

    public async Task<SummonerSeasonRecap> GetSeasonRecapAsync(Guid summonerId, CancellationToken ct)
    {
        var platform = await PlayerPlatformAsync(summonerId, ct);
        var season = await ResolveActiveSeasonAsync(DateTime.UtcNow, ct, platform);
        var key = $"stats:season-recap:v1:{summonerId}:{season.SeasonKey}:{season.StartMs}:{season.EndExclusiveMs}";
        return await ExecuteStatsRequestAsync("Failed to compute season recap.",
            async token => await cache.GetOrCreateAsync(key,
                cancel => new ValueTask<SummonerSeasonRecap>(ComputeSeasonRecapAsync(summonerId, season, cancel)),
                StatsCacheOptions, tags: [BuildSummonerStatsTag(summonerId)], cancellationToken: token), ct);
    }

    private async Task<SummonerSeasonRecap> ComputeSeasonRecapAsync(
        Guid summonerId, RankedSeasonWindow season, CancellationToken ct)
    {
        // Reuse the exact profile population, including negative eligibility decisions on archived rows.
        // Bound the chronological pass and return daily totals, not a second full match history.
        var games = await RankedGames(summonerId, season).Where(game => game.CurrentSeason)
            .OrderByDescending(game => game.MatchDate).ThenByDescending(game => game.MatchId)
            .Take(RecapGameLimit + 1).ToListAsync(ct);
        var truncated = games.Count > RecapGameLimit;
        if (truncated) games.RemoveAt(RecapGameLimit);

        var days = games.GroupBy(g => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(g.MatchDate).UtcDateTime))
            .OrderBy(day => day.Key)
            .Select(day => new SeasonRecapDay(day.Key, day.Count(), day.Count(g => g.Win),
                day.Sum(g => (long)g.Duration), day.Sum(g => (long)g.Kills), day.Sum(g => (long)g.Deaths),
                day.Sum(g => (long)g.Assists), day.Sum(g => (long)g.Cs), day.Sum(g => (long)g.Vision),
                day.Sum(g => (long)g.Damage)))
            .ToList();
        var champions = games.Where(g => g.ChampionId > 0).GroupBy(g => g.ChampionId)
            .Select(group => new RecapChampion(group.Key, group.Count(), group.Count(g => g.Win)))
            .OrderByDescending(c => c.Games).ThenByDescending(c => c.Wins).ThenBy(c => c.ChampionId)
            .ToList();

        var run = 0;
        var longest = 0;
        long? started = null, ended = null;
        for (var i = 0; i < games.Count; i++)
        {
            run = games[i].Win ? run + 1 : 0;
            if (run <= longest) continue;
            longest = run;
            started = games[i].MatchDate;
            ended = games[i - run + 1].MatchDate;
        }

        var records = new Dictionary<RankedGame, List<string>>();
        void Record(string name, Func<RankedGame, int> value)
        {
            // The most recent performance wins a tie. Combine honours from the same game.
            var best = games.MaxBy(value);
            if (best is null || value(best) <= 0) return;
            if (!records.TryGetValue(best, out var names)) records.Add(best, names = []);
            names.Add(name);
        }
        Record("kills", g => g.Kills);
        Record("assists", g => g.Assists);
        Record("damage", g => g.Damage);
        Record("cs", g => g.Cs);
        Record("vision", g => g.Vision);
        Record("duration", g => g.Duration);

        var positions = records.Count == 0 ? null :
            await HistoryPositionsAsync(summonerId, records.Keys.Min(g => g.MatchDate), ct);
        var highlights = records.Select(pair =>
        {
            var g = pair.Key;
            return new SeasonRecapHighlight(g.MatchId, g.MatchDate, g.ChampionId,
                RankedSoloHistory.NormalizeRole(g.TeamPosition), g.Win, g.Kills, g.Deaths, g.Assists,
                g.Cs, g.Vision, g.Damage, g.Duration, pair.Value,
                positions is not null && positions.TryGetValue(g.MatchId, out var index) ? index : null);
        }).ToList();

        return new SummonerSeasonRecap(season.SeasonKey, season.DisplayName, truncated, champions.Count,
            longest, started, ended, champions.FirstOrDefault(), days, highlights);
    }
}
