using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class SummonerConcurrencyTests(PostgresIntegrationFixture fixture)
{
    private TranscendenceContext CreateContext() =>
        new(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(fixture.ConnectionString)
            .Options);

    [Fact]
    public async Task ConcurrentProfileUpdates_FailFastThroughXmin()
    {
        var id = await SeedSummonerAsync();
        await using var firstContext = CreateContext();
        await using var secondContext = CreateContext();
        var first = await firstContext.Summoners.SingleAsync(x => x.Id == id);
        var second = await secondContext.Summoners.SingleAsync(x => x.Id == id);

        first.GameName = "First Writer";
        await firstContext.SaveChangesAsync();
        second.GameName = "Stale Writer";

        var act = () => secondContext.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task MatchBatch_merges_all_stale_activity_rows_without_reverting_newer_profiles()
    {
        var ids = new[] { await SeedSummonerAsync(), await SeedSummonerAsync() };
        await using var refresh = CreateContext();
        await using var import = CreateContext();
        var profiles = await refresh.Summoners.Where(s => ids.Contains(s.Id)).OrderBy(s => s.Id).ToListAsync();
        var players = await import.Summoners.Where(s => ids.Contains(s.Id)).ToListAsync();
        var now = TruncateToPostgresPrecision(DateTime.UtcNow);
        profiles[0].GameName = "New name";
        profiles[0].LastActiveAtUtc = now.AddMinutes(-3);
        profiles[1].LastActiveAtUtc = now;
        await refresh.SaveChangesAsync();
        foreach (var player in players) player.LastActiveAtUtc = now.AddMinutes(-1);
        await import.SaveChangesAsync();

        var actual = await import.Summoners.AsNoTracking().Where(s => ids.Contains(s.Id)).OrderBy(s => s.Id).ToListAsync();
        actual[0].GameName.Should().Be("New name");
        actual[0].LastActiveAtUtc.Should().Be(now.AddMinutes(-1));
        actual[1].LastActiveAtUtc.Should().Be(now);
    }

    [Fact]
    public async Task ConcurrentLastActiveUpdates_MergeToMonotonicMaximum()
    {
        var id = await SeedSummonerAsync();
        await using var firstContext = CreateContext();
        await using var secondContext = CreateContext();
        var first = await firstContext.Summoners.SingleAsync(x => x.Id == id);
        var second = await secondContext.Summoners.SingleAsync(x => x.Id == id);
        first.Version.Should().NotBe(0, "the uint row-version is populated from PostgreSQL xmin");
        // PostgreSQL timestamp columns persist microseconds while DateTime can carry 100 ns ticks.
        // Align the fixture values to the provider's real precision so this remains an ordering test,
        // not a platform-dependent sub-microsecond serialization assertion.
        var now = TruncateToPostgresPrecision(DateTime.UtcNow);
        var earlier = now.AddMinutes(-2);
        var later = now.AddMinutes(-1);

        first.LastActiveAtUtc = earlier;
        second.LastActiveAtUtc = later;
        await firstContext.SaveChangesAsync();
        await secondContext.SaveChangesAsync();

        await using var verificationContext = CreateContext();
        var persisted = await verificationContext.Summoners.AsNoTracking().SingleAsync(x => x.Id == id);
        persisted.LastActiveAtUtc.Should().Be(later);
    }

    private static DateTime TruncateToPostgresPrecision(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, value.Kind);

    private async Task<Guid> SeedSummonerAsync()
    {
        await using var context = CreateContext();
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            Puuid = $"concurrency-{Guid.NewGuid():N}",
            PlatformRegion = "NA1",
            Region = "AMERICAS",
            GameName = "Concurrency",
            TagLine = "NA1",
            UpdatedAt = DateTime.UtcNow
        };
        context.Summoners.Add(summoner);
        await context.SaveChangesAsync();
        return summoner.Id;
    }
}
