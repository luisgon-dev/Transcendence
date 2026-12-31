using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.IntegrationTests;

public sealed partial class BuildLabRealPostgresTests
{
    [Fact]
    public async Task BuildResourceEligibility_restarts_from_the_last_committed_uuid_and_counts_valid_lanes()
    {
        var patch = await SeedPatchAsync();
        var source = Guid.NewGuid();
        try
        {
            await using (var db = NewDb())
            {
                db.RuneVersions.Add(new RuneVersion
                {
                    PatchVersion = patch, RuneId = 8112, RunePathId = 8100, Name = "Electrocute"
                });
                db.BuildResourceSnapshots.Add(new BuildResourceSnapshot
                {
                    Id = source, Patch = patch, StartedAtUtc = DateTime.UtcNow, IsActive = true,
                    Status = BuildResourceSnapshotStatus.Ready, ProcessedMatchCount = 5, DurableBatchCounts = true
                });
                for (var i = 0; i < 5; i++)
                {
                    var match = AddGame(db, patch, i % 2 == 0, Luden, 0);
                    match.EndOfGameResult = "GameComplete";
                    if (i == 2) match.Duration = 89;
                    if (i == 3) match.Participants.Single(p => p.ChampionId == Ahri).TeamPosition = "Invalid";
                    db.BuildResourceProcessedMatches.Add(new BuildResourceProcessedMatch
                    {
                        SnapshotId = source, MatchId = match.Id
                    });
                }
                await db.SaveChangesAsync();
            }

            foreach (var expected in new[] { 2, 2, 1, 0 })
            {
                await using var db = NewDb();
                var refresher = new BuildResourceSnapshotRefresher(db, Options.Create(new BuildResourceSnapshotOptions
                {
                    MatchBatchSize = 2, MaxBatchesPerRun = 1
                }), NullLogger<BuildResourceSnapshotRefresher>.Instance);
                var result = await refresher.RefreshAsync(patch, false, CancellationToken.None);
                result.ProcessedMatchCount.Should().Be(expected);
                var active = await db.BuildResourceSnapshots.SingleAsync(s => s.Patch == patch && s.IsActive);
                if (expected > 0)
                {
                    active.Id.Should().Be(source);
                    continue;
                }
                active.Id.Should().Be(result.SnapshotId);
                active.ProcessedMatchCount.Should().Be(5);
                active.LastScanCompletedAtUtc.Should().BeNull();
                var rune = await db.BuildResourceStats.SingleAsync(r => r.SnapshotId == active.Id);
                rune.Games.Should().Be(3);
                rune.Wins.Should().Be(2);
                (await db.BuildResourcePopulationStats.Where(p => p.SnapshotId == active.Id)
                    .SumAsync(p => p.Games)).Should().Be(7);
            }
        }
        finally
        {
            await DeactivatePatchAsync(patch);
        }
    }
}
