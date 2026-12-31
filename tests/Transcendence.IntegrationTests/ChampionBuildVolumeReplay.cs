using System.Diagnostics;
using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Analytics;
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
            ? Math.Clamp(requested, 768, 100_000) : 1280;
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
        var compute = Options.Create(new ChampionAnalyticsComputeOptions());
        var reads = new SourceReads();
        var pressure = new ReplayPressure(reads) { Soft = true };
        var connections = new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(reads).Options;
        using var logs = LoggerFactory.Create(builder => builder.AddConsole());
        async Task<int> RunWorkerAsync(int pages, bool retain = false, bool shortRun = false)
        {
            await using var worker = new TranscendenceContext(connections);
            var budget = new ChampionBuildReadBudget(gate);
            var builds = new ChampionBuildComputeService(worker, compute, NullLogger<ChampionBuildComputeService>.Instance, readBudget: budget);
            var refresher = new PrecomputedAnalyticsRefresher(worker, builds, new ChampionProComputeService(worker, compute),
                Options.Create(new TieringOptions()), logs.CreateLogger<PrecomputedAnalyticsRefresher>(),
                Options.Create(new PrecomputedAnalyticsOptions
                {
                    BuildLargePairGames = shortRun ? count : 100, BuildMaxRunSeconds = shortRun ? 1 : 45,
                    BuildCheckpointPagesPerRun = pages, RetainPublishedBuildInputs = retain
                }),
                storageGate: gate, buildPressure: pressure, buildReadBudget: budget);
            return await refresher.RefreshBuildsAsync(patch, default);
        }

        var elapsed = Stopwatch.StartNew();
        (await RunWorkerAsync(64)).Should().Be(0);
        var workId = await db.Set<ChampionBuildWork>().Where(w => w.Patch == patch).Select(w => w.Id).SingleAsync();
        var pages = db.Set<ChampionBuildWorkPage>().AsNoTracking().Where(p => p.WorkId == workId);
        var first = await pages.SingleAsync(p => p.Revision != null);
        var sourceBatches = await pages.CountAsync();
        sourceBatches.Should().Be((count + 127) / 128, "new pages should be filled in order without scattered partial buckets");
        (await pages.AnyAsync(page => page.Bucket != 0)).Should().BeFalse();
        // Resume an older 256-member page alongside new pages without changing its persisted membership.
        var legacy = await pages.Where(p => p.Revision == null).OrderBy(p => p.Number).Take(2).ToListAsync();
        var combined = legacy[0].Members.Concat(legacy[1].Members).ToArray();
        await pages.Where(p => p.Number == legacy[0].Number).ExecuteUpdateAsync(s => s.SetProperty(p => p.Members, combined));
        await pages.Where(p => p.Number == legacy[1].Number).ExecuteDeleteAsync();
        var totalPages = sourceBatches - 1;
        (await db.ChampionBuildSnapshots.AnyAsync(s => s.Patch == patch)).Should().BeFalse();
        var corrected = new Guid(first.Members.AsSpan(0,16));
        await db.MatchParticipants.Where(p => p.Id == corrected).ExecuteUpdateAsync(s => s.SetProperty(p => p.Win,p => !p.Win));
        await db.Database.ExecuteSqlAsync($"""
            UPDATE "MatchParticipantItemPurchases" t SET "TimestampMs"=t."TimestampMs"+1700
            FROM "MatchParticipants" p WHERE p."Id"={corrected} AND t."MatchId"=p."MatchId" AND t."ParticipantId"=p."ParticipantId"
            """);
        pressure.Soft = false;
        var inCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.BeforeCapture = async () => { inCapture.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
        var firstWorker = RunWorkerAsync(64, shortRun: true);
        await inCapture.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            (await RunWorkerAsync(1)).Should().Be(0);
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        finally { release.SetResult(); }
        (await firstWorker).Should().Be(0);
        reads.Captures.Should().Be(3, "a slow legacy page must commit both halves and yield before starting another page");
        var second = await pages.SingleAsync(p => p.Revision != null && (p.Bucket != first.Bucket || p.Number != first.Number));
        second.Members.Should().Equal(combined);
        for (var i = 0; i < totalPages && await pages.AnyAsync(p => p.Bucket == first.Bucket && p.Number == first.Number && p.Revision != null); i++)
            (await RunWorkerAsync(Math.Min(64, await pages.CountAsync(p => p.Revision == null)))).Should().Be(0);
        var invalid = await pages.SingleAsync(p => p.Revision == null);
        (invalid.Bucket,invalid.Number).Should().Be((first.Bucket,first.Number));
        var retained = await pages.SingleAsync(p => p.Bucket == second.Bucket && p.Number == second.Number);
        retained.Inputs.Should().Equal(second.Inputs!);
        retained.Revision.Should().Be(second.Revision);
        reads.Captures.Should().Be(sourceBatches);
        totalPages.Should().BeGreaterThan(2);
        reads.Verifications.Should().Be(1, "the first changed page exhausted the repair budget");
        var stageBytes = await db.Database.SqlQuery<long>($"""
            SELECT COALESCE(sum(octet_length("Inputs")),0)::bigint AS "Value" FROM "ChampionBuildWorkPage" WHERE "WorkId"={workId}
            """).SingleAsync();
        pressure.HardAfterProofs = reads.Verifications + 1;
        (await RunWorkerAsync(1)).Should().Be(0);
        reads.Verifications.Should().Be(2, "hard pressure must interrupt verification after one read");
        reads.Captures.Should().Be(sourceBatches + 1);
        (await pages.CountAsync(p => p.Revision != null)).Should().Be(totalPages);
        (await db.ChampionBuildSnapshots.AnyAsync(s => s.Patch == patch)).Should().BeFalse();
        pressure.HardAfterProofs = int.MaxValue;
        pressure.Soft = true;
        gate.BlockWork = true;
        (await RunWorkerAsync(64)).Should().Be(0);
        reads.Verifications.Should().Be(2);
        gate.BlockWork = false;
        var last = await pages.OrderByDescending(p => p.Bucket).ThenByDescending(p => p.Number).FirstAsync();
        var removed = new Guid(last.Members.AsSpan(last.Members.Length - 16,16));
        await db.MatchParticipants.Where(p => p.Id == removed).ExecuteUpdateAsync(s => s.SetProperty(p => p.TeamPosition,"TOP"));
        var finalStart = elapsed.Elapsed;
        (await RunWorkerAsync(64)).Should().Be(2);
        var publishedAt = elapsed.Elapsed;
        var repaired = last.Members.Length > 16 ? 1 : 0;
        reads.Captures.Should().Be(sourceBatches + 1 + repaired);
        reads.Verifications.Should().Be(2 + (sourceBatches - 1),
            "the successful attempt must recheck every unchanged page in full");
        (await pages.AnyAsync()).Should().BeFalse();
        (await db.Set<ChampionBuildWork>().AnyAsync(w => w.Id == workId)).Should().BeFalse();

        var snapshots = await db.ChampionBuildSnapshots.AsNoTracking().Where(x => x.Patch == patch).ToListAsync();
        snapshots.Select(s => s.RankScope).Should().BeEquivalentTo(["ALL", "EMERALD_PLUS"]);
        snapshots.Select(s => s.ComputedAtUtc).Distinct().Should().ContainSingle();
        var canonical = new ChampionBuildComputeService(db, compute, NullLogger<ChampionBuildComputeService>.Instance);
        foreach (var snapshot in snapshots)
        {
            var rank = snapshot.RankScope == "ALL" ? null : snapshot.RankScope;
            var expected = await canonical.ComputeBuildsAsync(98,"MIDDLE",rank,null,patch,default);
            snapshot.Payload.Should().Be(BuildSnapshotSerialization.Serialize(expected));
        }
        var allRanks = BuildSnapshotSerialization.Deserialize(snapshots.Single(s => s.RankScope == "ALL").Payload);
        allRanks!.SkillOrder.Should().NotBeNull();
        allRanks.CoreBuildPath.Should().NotBeNullOrEmpty();
        allRanks.Boots.Should().NotBeNullOrEmpty();
        gate.Pages.Should().BeGreaterThan(3);
        output.WriteLine($"Checkpoint pages {totalPages}, captures {reads.Captures}, verification queries {reads.Verifications}, repeated proof queries after hard pressure 1, retained compressed inputs {stageBytes} bytes, final publication tick {(publishedAt-finalStart).TotalSeconds:F2}s, worker time {publishedAt.TotalSeconds:F2}s.");
        using var process = Process.GetCurrentProcess();
        output.WriteLine($"Large-pair replay published {count} skill orders and {purchases} ordered purchases in {elapsed.Elapsed.TotalSeconds:F2}s across {gate.Pages} leased reads. The longest read took {gate.MaximumSeconds:F3}s. The test host's peak working set was {process.PeakWorkingSet64 / 1048576d:F0} MiB.");
        if (count == 768)
        {
            var scope = db.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId == 98);
            async Task BeginNextGenerationAsync()
            {
                await scope.ExecuteUpdateAsync(s => s.SetProperty(p => p.AttemptedAtUtc, DateTime.UnixEpoch));
                (await RunWorkerAsync(1)).Should().Be(0);
                (await db.ChampionBuildSnapshots.CountAsync(s => s.Patch == patch)).Should().Be(2);
            }
            await BeginNextGenerationAsync();
            // The retained refresh must share large-scope slots with first publications, even on a busy disk.
            foreach (var id in new[] { 99, 100 })
                db.Add(new ChampionBuildRefreshScope { Patch = patch, ChampionId = id, Role = "MIDDLE",
                    EligibleGames = count, AttemptedAtUtc = DateTime.UnixEpoch });
            await db.SaveChangesAsync();
            var waiting = db.Set<ChampionBuildRefreshScope>().Where(s => s.Patch == patch && s.ChampionId >= 99);
            var previousAttempt = await scope.Select(s => s.AttemptedAtUtc).SingleAsync();
            gate.BlockWork = true;
            await RunWorkerAsync(1);
            (await waiting.CountAsync(s => s.AttemptedAtUtc > previousAttempt)).Should().Be(1);
            await RunWorkerAsync(1);
            (await scope.Select(s => s.AttemptedAtUtc).SingleAsync()).Should().BeAfter(previousAttempt);
            gate.BlockWork = false;
            await waiting.ExecuteDeleteAsync();
            await db.MatchParticipants.Where(p => p.Id == removed).ExecuteUpdateAsync(s => s.SetProperty(p => p.TeamPosition,"MIDDLE"));
            var changedScope = await db.Set<ChampionBuildWork>().SingleAsync(w => w.Patch == patch);
            var captured = await db.Set<ChampionBuildWorkPage>().AsNoTracking().SingleAsync(p => p.WorkId == changedScope.Id && p.Revision != null);
            var pendingPages = await db.Set<ChampionBuildWorkPage>().CountAsync(p => p.WorkId == changedScope.Id && p.Revision == null);
            for (var remaining = pendingPages; remaining > 1; remaining--)
                (await RunWorkerAsync(1)).Should().Be(0);
            (await RunWorkerAsync(1)).Should().Be(0);
            (await db.Set<ChampionBuildWorkPage>().AsNoTracking().CountAsync(p => p.WorkId == changedScope.Id && p.Revision == captured.Revision))
                .Should().Be(1);
            (await RunWorkerAsync(1, retain: true)).Should().Be(2);
            foreach (var snapshot in await db.ChampionBuildSnapshots.AsNoTracking().Where(s => s.Patch == patch).ToListAsync())
            {
                var rank = snapshot.RankScope == "ALL" ? null : snapshot.RankScope;
                var expected = await canonical.ComputeBuildsAsync(98, "MIDDLE", rank, null, patch, default);
                snapshot.Payload.Should().Be(BuildSnapshotSerialization.Serialize(expected));
            }
            var previousCaptures = reads.Captures;
            var previousVerifications = reads.Verifications;
            var published = DateTime.UtcNow.AddMinutes(-11);
            await scope.ExecuteUpdateAsync(s => s.SetProperty(p => p.AttemptedAtUtc, published)
                .SetProperty(p => p.CompletedAtUtc, published));
            (await RunWorkerAsync(1, retain: true)).Should().Be(0,
                "retained inputs outlive the attempt deadline but a published build is still fresh");
            reads.Verifications.Should().Be(previousVerifications);
            await scope.ExecuteUpdateAsync(s => s.SetProperty(p => p.AttemptedAtUtc, DateTime.UnixEpoch));
            (await RunWorkerAsync(1, retain: true)).Should().Be(2);
            reads.Captures.Should().Be(previousCaptures);
            await db.ChampionRoleTierStats.Where(s => s.Patch == patch)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Games,0).SetProperty(p => p.ComputedAtUtc, DateTime.UtcNow));
            (await RunWorkerAsync(1)).Should().Be(0);
            (await db.ChampionBuildSnapshots.AnyAsync(s => s.Patch == patch)).Should().BeFalse();
            (await db.Set<ChampionBuildWork>().AnyAsync(w => w.Patch == patch)).Should().BeFalse();
        }
    }

    internal sealed class SourceReads : DbCommandInterceptor
    {
        internal Func<Task>? BeforeCapture;
        internal int Captures;
        internal int Verifications;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("AS \"Revision\"", StringComparison.Ordinal))
            {
                ((Guid[])command.Parameters["ids"].Value!).Length.Should().BeInRange(1, 128);
                if (command.CommandText.Contains("AS \"Items\"", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref Captures);
                    if (Interlocked.Exchange(ref BeforeCapture,null) is { } pause) await pause();
                }
                else
                {
                    command.CommandText.Should().Contain("\"LoadoutRevision\"")
                        .And.NotContain("\"MatchParticipantItems\"").And.NotContain("\"MatchParticipantRunes\"");
                    Interlocked.Increment(ref Verifications);
                }
            }
            return await base.ReaderExecutingAsync(command,eventData,result,ct);
        }
    }

    private sealed class ReplayPressure(SourceReads reads) : IAnalyticsPressureGate
    {
        internal bool Soft;
        internal int HardAfterProofs = int.MaxValue;

        public ValueTask<bool> CanContinueAsync(AnalyticsProjectionMode mode, CancellationToken cancellationToken) =>
            ValueTask.FromResult(reads.Verifications < HardAfterProofs && (!Soft || mode == AnalyticsProjectionMode.Incremental));
    }

    private sealed class CountedGate : IStorageMaintenanceSliceGate
    {
        internal int Pages;
        internal double MaximumSeconds;
        private readonly AsyncLocal<bool> held = new();
        internal bool BlockWork;
        public StorageMaintenanceSlice? TryAcquire(string workload, CancellationToken ct, int? maximumSeconds = null)
        {
            if (BlockWork && workload == "champion-build-page") return null;
            held.Value.Should().BeFalse();
            held.Value = true;
            if (workload == "champion-build-page") Pages++;
            return new StorageMaintenanceSlice(null, ct, TimeSpan.FromSeconds(60), (expired, elapsed) =>
            {
                held.Value = false;
                if (workload == "champion-build-page") MaximumSeconds = Math.Max(MaximumSeconds, elapsed);
            });
        }
    }
}
