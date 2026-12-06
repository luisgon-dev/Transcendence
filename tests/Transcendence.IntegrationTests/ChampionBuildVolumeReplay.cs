using System.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics.Implementations;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Operations;
using Xunit.Abstractions;

namespace Transcendence.IntegrationTests;

internal static class ChampionBuildVolumeReplay
{
    internal static async Task RunAsync(TranscendenceContext db, string sourcePatch, ITestOutputHelper output)
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable("BUILD_VOLUME_REPLAY_ROWS"), out var requested)
            ? Math.Clamp(requested, 128, 100_000) : 128;
        const string patch = "build-volume-16.23";
        var timelinePath = Path.Combine(AppContext.BaseDirectory, "../../../../..", "tests",
            "Transcendence.IntegrationTests", "Fixtures", "shen-middle-timelines.json");
        var timelines = await File.ReadAllTextAsync(timelinePath);
        int purchases;
        await using (var seed = await db.Database.BeginTransactionAsync())
        {
            db.Database.SetCommandTimeout(180);
            await db.Database.ExecuteSqlAsync($"""
                CREATE TEMP TABLE volume_inputs ON COMMIT DROP AS
                WITH templates AS (
                    SELECT p."Id",p."MatchId",p."ParticipantId",row_number() OVER (ORDER BY p."Id")-1 AS n FROM "MatchParticipants" p JOIN "Matches" m ON m."Id"=p."MatchId"
                    WHERE m."Patch"={sourcePatch} AND p."ChampionId"=98 AND p."TeamPosition"='MIDDLE'
                )
                SELECT i,uuidv7() AS participant,uuidv7() AS match,t."Id" AS template,t."MatchId" AS original,t."ParticipantId" AS slot
                FROM generate_series(0,{count}-1) i JOIN templates t ON t.n=i%(SELECT count(*) FROM templates)
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Matches" SELECT v.* FROM volume_inputs s JOIN "Matches" m ON m."Id"=s.original
                CROSS JOIN LATERAL jsonb_populate_record(NULL::"Matches",to_jsonb(m)||jsonb_build_object('Id',s.match,'MatchId','build-volume-'||s.i,'Patch',{patch}::text)) v
                """);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "MatchParticipants" SELECT v.* FROM volume_inputs s JOIN "MatchParticipants" p ON p."Id"=s.template
                CROSS JOIN LATERAL jsonb_populate_record(NULL::"MatchParticipants",to_jsonb(p)||jsonb_build_object('Id',s.participant,'MatchId',s.match)) v
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MatchParticipantItems" ("MatchParticipantId","SlotIndex","ItemId","PatchVersion")
                SELECT s.participant,i."SlotIndex",i."ItemId",{patch} FROM volume_inputs s JOIN "MatchParticipantItems" i ON i."MatchParticipantId"=s.template
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MatchParticipantRunes" ("MatchParticipantId","RuneId","PatchVersion","SelectionTree","SelectionIndex","StyleId")
                SELECT s.participant,r."RuneId",{patch},r."SelectionTree",r."SelectionIndex",r."StyleId" FROM volume_inputs s
                JOIN "MatchParticipantRunes" r ON r."MatchParticipantId"=s.template
                """);
            await db.Database.ExecuteSqlAsync($"""
                CREATE TEMP TABLE volume_timelines ON COMMIT DROP AS
                SELECT n-1 AS idx, timeline FROM jsonb_array_elements({timelines}::jsonb) WITH ORDINALITY AS t(timeline,n)
                """);
            purchases = await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "MatchParticipantItemPurchases" ("MatchId","ParticipantId","PurchaseIndex","ItemId","TimestampMs","Category")
                SELECT s.match,s.slot,(p->>'Index')::integer,(p->>'Item')::integer,(p->>'Ms')::integer,(p->>'Category')::integer
                FROM volume_inputs s JOIN volume_timelines t ON t.idx=s.i%(SELECT count(*) FROM volume_timelines)
                CROSS JOIN LATERAL jsonb_array_elements(t.timeline->'Purchases') p
                """);
            var skills = await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "MatchParticipantSkillOrders" ("MatchId","ParticipantId","Sequence","FirstThree","MaxOrder")
                SELECT s.match,s.slot,t.timeline->>'Sequence',t.timeline->>'FirstThree',t.timeline->>'MaxOrder'
                FROM volume_inputs s JOIN volume_timelines t ON t.idx=s.i%(SELECT count(*) FROM volume_timelines)
                """);
            skills.Should().Be(count);
            purchases.Should().BeGreaterThan(count);
            db.Add(new ChampionRoleTierStat { Patch = patch, ChampionId = 98, Role = "MIDDLE", PlatformRegion = "NA1",
                RankTier = "ALL", Games = count, ComputedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
            await seed.CommitAsync();
            db.Database.SetCommandTimeout(30);
        }
        var gate = new CountedGate();
        await db.Database.ExecuteSqlRawAsync("""
            ANALYZE "Matches"; ANALYZE "MatchParticipants"; ANALYZE "MatchParticipantItems"; ANALYZE "MatchParticipantRunes"; ANALYZE "Ranks";
            ANALYZE "MatchParticipantItemPurchases"; ANALYZE "MatchParticipantSkillOrders"
            """);
        var budget = new ChampionBuildReadBudget(gate);
        var compute = Options.Create(new ChampionAnalyticsComputeOptions());
        var builds = new ChampionBuildComputeService(db, compute, NullLogger<ChampionBuildComputeService>.Instance, readBudget: budget);
        var pro = new ChampionProComputeService(db, compute);
        using var logs = LoggerFactory.Create(builder => builder.AddConsole());
        var refresher = new PrecomputedAnalyticsRefresher(db, builds, pro, Options.Create(new TieringOptions()),
            logs.CreateLogger<PrecomputedAnalyticsRefresher>(), Options.Create(new PrecomputedAnalyticsOptions { BuildLargePairGames = 100 }),
            storageGate: gate, buildReadBudget: budget);
        var elapsed = Stopwatch.StartNew();
        (await refresher.RefreshBuildsAsync(patch, default)).Should().Be(2);
        var snapshots = await db.ChampionBuildSnapshots.AsNoTracking().Where(x => x.Patch == patch).ToListAsync();
        snapshots.Select(s => s.RankScope).Should().BeEquivalentTo(["ALL", "EMERALD_PLUS"]);
        snapshots.Select(s => s.ComputedAtUtc).Distinct().Should().ContainSingle();
        var allRanks = BuildSnapshotSerialization.Deserialize(snapshots.Single(s => s.RankScope == "ALL").Payload);
        allRanks!.SkillOrder.Should().NotBeNull();
        allRanks.CoreBuildPath.Should().NotBeNullOrEmpty();
        allRanks.Boots.Should().NotBeNullOrEmpty();
        gate.Pages.Should().BeGreaterThan(3);
        using var process = Process.GetCurrentProcess();
        output.WriteLine($"Large-pair replay published {count} skill orders and {purchases} ordered purchases in {elapsed.Elapsed.TotalSeconds:F2}s across {gate.Pages} leased reads. The longest read took {gate.MaximumSeconds:F3}s. The test host's peak working set was {process.PeakWorkingSet64 / 1048576d:F0} MiB.");
    }

    private sealed class CountedGate : IStorageMaintenanceSliceGate
    {
        internal int Pages;
        internal double MaximumSeconds;
        public StorageMaintenanceSlice TryAcquire(string workload, CancellationToken ct, int? maximumSeconds = null)
        {
            if (workload == "champion-build-page") Pages++;
            return new StorageMaintenanceSlice(null, ct, TimeSpan.FromSeconds(60), (expired, elapsed) =>
            {
                if (workload == "champion-build-page") MaximumSeconds = Math.Max(MaximumSeconds, elapsed);
            });
        }
    }
}
