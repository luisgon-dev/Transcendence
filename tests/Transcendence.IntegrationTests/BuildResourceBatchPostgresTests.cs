using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class BuildResourceBatchPostgresTests(PostgresIntegrationFixture fixture)
{
    private TranscendenceContext NewDb() =>
        new(new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString).Options);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidWriteRollsBackCountsAndReceipts(bool retired)
    {
        await using var db = NewDb();
        var snapshotId = Guid.NewGuid();
        var receipt = Guid.NewGuid();
        var resource = new BuildResourceStat
        {
            Id = Guid.NewGuid(), SnapshotId = snapshotId, Role = "JUNGLE", PlatformRegion = "KR",
            ChampionId = 64, ResourceType = "item", ResourceId = 3078, Games = 3, Wins = 1
        };
        var population = new BuildResourcePopulationStat
        {
            Id = Guid.NewGuid(), SnapshotId = snapshotId, Role = "JUNGLE", PlatformRegion = "KR",
            ChampionId = 64, Games = 10
        };
        db.AddRange(new BuildResourceSnapshot
        {
            Id = snapshotId, Patch = $"r-{snapshotId:N}"[..12], ProcessedMatchCount = 1,
            StartedAtUtc = DateTime.UtcNow, Status = BuildResourceSnapshotStatus.Ready, IsActive = true
        }, resource, population, new BuildResourceProcessedMatch { SnapshotId = snapshotId, MatchId = receipt });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        try
        {
            var batch = new BuildResourceBatch(snapshotId, [Guid.NewGuid(), retired ? Guid.NewGuid() : receipt]);
            if (retired)
                await db.BuildResourceSnapshots.Where(r => r.Id == snapshotId).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, BuildResourceSnapshotStatus.Retired).SetProperty(x => x.IsActive, false));
            resource.Id = Guid.CreateVersion7();
            resource.Games = resource.Wins = 1;
            population.Id = Guid.CreateVersion7();
            population.Games = 1;
            batch.Resources.Add(resource);
            batch.Populations.Add(population);
            batch.Resources.Add(new BuildResourceStat
            {
                Id = Guid.NewGuid(), SnapshotId = snapshotId, Role = "JUNGLE", PlatformRegion = "KR",
                ChampionId = 64, ResourceType = "rune", ResourceId = 8005, Games = 1, Wins = 1
            });
            Func<Task> write = () => batch.CommitAsync(db, false, default);
            if (retired)
                await write.Should().ThrowAsync<DbUpdateConcurrencyException>();
            else
                (await write.Should().ThrowAsync<Npgsql.PostgresException>()).Which.SqlState
                    .Should().Be(Npgsql.PostgresErrorCodes.UniqueViolation);

            var retained = await db.BuildResourceStats.SingleAsync(r => r.SnapshotId == snapshotId);
            retained.Games.Should().Be(3);
            retained.Wins.Should().Be(1);
            (await db.BuildResourcePopulationStats.SingleAsync(r => r.SnapshotId == snapshotId)).Games.Should().Be(10);
            (await db.BuildResourceSnapshots.SingleAsync(r => r.Id == snapshotId)).ProcessedMatchCount.Should().Be(1);
            (await db.BuildResourceProcessedMatches.SingleAsync(r => r.SnapshotId == snapshotId)).MatchId.Should().Be(receipt);
        }
        finally
        {
            await db.BuildResourceSnapshots.Where(r => r.Id == snapshotId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task BuildAtlasResumesAndAddsToExactlyTheSameResourceAndPopulationKeys()
    {
        const int size = 3;
        var patch = $"r-{Guid.NewGuid():N}"[..12];
        var commands = new List<string>();
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted])
            .Options);
        var options = new BuildResourceSnapshotOptions { MatchBatchSize = size, MaxBatchesPerRun = 1 };
        var refresher = new BuildResourceSnapshotRefresher(db, Options.Create(options),
            NullLogger<BuildResourceSnapshotRefresher>.Instance);
        db.Patches.Add(new Patch { Version = patch, ReleaseDate = DateTime.UtcNow });
        db.ItemVersions.Add(new ItemVersion
        {
            PatchVersion = patch, ItemId = 3078, Name = "Trinity Force", PriceTotal = 3333, InStore = true,
            Tags = ["Damage"], BuildsFrom = [3057], BuildsInto = []
        });
        for (var i = 0; i < 6; i++)
            db.RuneVersions.Add(new RuneVersion { PatchVersion = patch, RuneId = 8005 + i, Name = $"Rune {i}", RunePathId = 8000 });

        var players = Enumerable.Range(1, 10).Select(i => new Summoner
        {
            Id = Guid.NewGuid(), Puuid = $"{patch}-{i}", RiotSummonerId = $"{patch}-{i}", PlatformRegion = "NA1", Region = "AMERICAS"
        }).ToArray();
        db.Summoners.AddRange(players);
        async Task SeedAsync(int page)
        {
            if (page > 0) db.Summoners.AttachRange(players);
            for (var i = 0; i < size; i++)
            {
                var match = new Match
                {
                    Id = Guid.CreateVersion7(), MatchId = $"{patch}-{page}-{i}", Patch = patch,
                    Status = FetchStatus.Success, PlatformRegion = "NA1", QueueId = 420,
                    Duration = 1200, EndOfGameResult = "GameComplete", FetchedAt = DateTime.UtcNow
                };
                for (var j = 1; j <= 10; j++)
                {
                    var player = new MatchParticipant
                    {
                        Match = match, ParticipantId = j, Summoner = players[j - 1],
                        TeamPosition = "TOP", ChampionId = i * 10 + j, Win = page == 0
                    };
                    for (var slot = 0; slot < 2; slot++)
                        player.Items.Add(new MatchParticipantItem { SlotIndex = slot, ItemId = 3078, PatchVersion = patch });
                    for (var k = 0; k < 6; k++)
                        player.Runes.Add(new MatchParticipantRune { RuneId = 8005 + k, PatchVersion = patch,
                            SelectionIndex = k, StyleId = 8000 });
                    db.Add(player);
                }
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        try
        {
            for (var page = 0; page < 3; page++)
            {
                await SeedAsync(page);
                commands.Clear();
                var result = await refresher.RefreshAsync(patch, false, default);
                commands.Should().Contain(c => c.Contains("INSERT INTO \"BuildResourceStats\""));
                commands.Should().NotContain(c => c.Contains("FROM \"BuildResourceStats\"") ||
                    c.Contains("FROM \"BuildResourcePopulationStats\""), "a page must not load prior counts");
                result.ResourceWrites.Should().Be(size * 70);
                result.PopulationWrites.Should().Be(size * 10);
                result.ProcessedMatchCount.Should().Be(size);
                result.Deferred.Should().BeTrue();
                var snapshot = await db.BuildResourceSnapshots.AsNoTracking().SingleAsync(x => x.Patch == patch);
                snapshot.ProcessedMatchCount.Should().Be((page + 1) * size);
                (await db.BuildResourceProcessedMatches.CountAsync(r => r.SnapshotId == snapshot.Id))
                    .Should().Be(snapshot.ProcessedMatchCount);
                var resources = await db.BuildResourceStats.AsNoTracking().Where(x => x.SnapshotId == snapshot.Id).ToListAsync();
                resources.Should().HaveCount(size * 70);
                resources.Should().OnlyContain(r => r.Games == page + 1 && r.Wins == 1);
                var populations = await db.BuildResourcePopulationStats.AsNoTracking().Where(x => x.SnapshotId == snapshot.Id).ToListAsync();
                populations.Should().HaveCount(size * 10);
                populations.Should().OnlyContain(r => r.Games == page + 1);
                if (page == 0)
                {
                    snapshot.IsActive.Should().BeFalse();
                    await refresher.RefreshAsync(patch, false, default);
                }
                else snapshot.IsActive.Should().BeTrue();
            }
            (await refresher.RefreshAsync(patch, false, default)).ProcessedMatchCount.Should().Be(0);

            var oldId = await db.BuildResourceSnapshots.Where(s => s.Patch == patch).Select(s => s.Id).SingleAsync();
            await db.BuildResourceSnapshots.Where(s => s.Id == oldId).ExecuteUpdateAsync(s => s.SetProperty(x => x.EligibilityVersion, 0));
            await db.Matches.Where(m => m.Patch == patch && m.MatchId.StartsWith(patch + "-0-"))
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Duration, 200));

            for (var page = 0; page < 3; page++)
            {
                var replay = await refresher.RefreshAsync(patch, false, default);
                replay.ProcessedMatchCount.Should().Be(size);
                replay.Deferred.Should().BeTrue();
                (await db.BuildResourceSnapshots.AnyAsync(s => s.Id == oldId && s.IsActive)).Should().BeTrue();
            }
            var complete = await refresher.RefreshAsync(patch, false, default);
            complete.Deferred.Should().BeFalse();
            var current = await db.BuildResourceSnapshots.SingleAsync(s => s.Patch == patch && s.IsActive);
            current.Id.Should().NotBe(oldId);
            current.ProcessedMatchCount.Should().Be(size * 3);
            var stats = await db.BuildResourceStats.Where(r => r.SnapshotId == current.Id).ToListAsync();
            stats.Should().HaveCount(size * 70);
            stats.Should().OnlyContain(r => r.Games == 2 && r.Wins == 0);
            (await db.BuildResourcePopulationStats.Where(r => r.SnapshotId == current.Id).SumAsync(r => r.Games))
                .Should().Be(size * 20);
        }
        finally
        {
            await db.BuildResourceSnapshots.Where(x => x.Patch == patch).ExecuteDeleteAsync();
            await db.Matches.Where(x => x.Patch == patch).ExecuteDeleteAsync();
            var ids = players.Select(p => p.Id).ToArray();
            await db.Summoners.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
            await db.ItemVersions.Where(x => x.PatchVersion == patch).ExecuteDeleteAsync();
            await db.RuneVersions.Where(x => x.PatchVersion == patch).ExecuteDeleteAsync();
            await db.Patches.Where(x => x.Version == patch).ExecuteDeleteAsync();
        }
    }
}
