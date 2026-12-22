using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Jobs.Priority;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class RankedRefreshIndexTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task RegionalAndGlobalSlotsMatchCanonicalOrderAcrossBootstrapChangesAndRollback()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var cutoff = DateTime.UtcNow.AddMinutes(-5);
        var region = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        string[] tiers = [$"IRON-{region}".ToUpperInvariant(), $"MASTER-{other}".ToUpperInvariant()];
        var players = Enumerable.Range(0, 14).Select(i => new Summoner
        {
            Id = Guid.NewGuid(), Puuid = Guid.NewGuid().ToString("N"), PlatformRegion = i % 4 == 0 ? other : region,
            GameName = i == 6 ? null : $"candidate{i}", TagLine = "test", UpdatedAt = cutoff.AddMinutes(i / 2 - 6),
            LastActiveAtUtc = i % 3 == 0 ? null : cutoff,
            Ranks = [new Rank { QueueType = "RANKED_SOLO_5x5", Tier = tiers[i % 2] }]
        }).ToArray();
        db.Summoners.AddRange(players);
        await db.SaveChangesAsync();
        async Task Compare()
        {
            foreach (var platform in new string?[] { region, null })
            {
                var oldest = await RankedRefreshIndex.ReadHighEloAsync(db, tiers, platform, cutoff, 3, default, true);
                var canonical = await RankedRefreshIndex.ReadHighEloAsync(db, tiers, platform, cutoff, 3, default, false);
                oldest.Select(x => x.Id).Should().Equal(canonical.Select(x => x.Id));
                oldest.Should().HaveCount(3);
            }
            foreach (var platform in new string?[] { region, null })
            foreach (var activeOnly in new[] { false, true })
            {
                var result = await RankedRefreshIndex.ReadAsync(db, tiers, platform, activeOnly, cutoff, 3, default);
                foreach (var tier in tiers)
                {
                    var expected = await db.Ranks.Where(r => r.Tier == tier && r.QueueType == "RANKED_SOLO_5x5" &&
                            r.Summoner!.GameName != null && r.Summoner.TagLine != null &&
                            (platform == null || r.Summoner.PlatformRegion == platform) &&
                            (!activeOnly || r.Summoner.LastActiveAtUtc != null) && r.Summoner.UpdatedAt <= cutoff)
                        .OrderBy(r => r.Summoner!.UpdatedAt).ThenBy(r => r.SummonerId).Take(3).Select(r => r.SummonerId).ToListAsync();
                    result.Where(x => x.Tier == tier).Select(x => x.Id).Should().Equal(expected);
                }
            }
        }
        async Task DrainAsync(bool reconcile = true)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (await RankedRefreshIndex.AdvanceAsync(db, timeout.Token, 7, reconcile))
                timeout.Token.ThrowIfCancellationRequested();
        }
        await Compare();
        await DrainAsync();
        await Compare();
        players[1].Ranks.Single().Tier = tiers[0];
        players[0].LastActiveAtUtc = cutoff;
        players[2].UpdatedAt = cutoff.AddMinutes(1);
        players[6].GameName = "eligible";
        db.Ranks.Remove(players[3].Ranks.Single());
        await db.SaveChangesAsync();
        await Compare();
        var repository = scope.ServiceProvider.GetRequiredService<ISummonerRepository>();
        await repository.MarkRiotIdRefreshedAsync(region, "candidate1", "test", cutoff.AddHours(1));
        await Compare();
        await repository.AddOrUpdateSummonerAsync(new Summoner
        {
            Puuid = players[4].Puuid, PlatformRegion = other, GameName = "renamed", TagLine = "test"
        }, default);
        await Compare();
        await DrainAsync(reconcile: false);
        (await db.Set<RankedRefreshChange>().AnyAsync()).Should().BeFalse();
        await Compare();
        await using (var rollback = await db.Database.BeginTransactionAsync())
        {
            players[5].PlatformRegion = other;
            await db.SaveChangesAsync();
            await rollback.RollbackAsync();
        }
        await Compare();
        await DrainAsync();
        await Compare();
    }
}
