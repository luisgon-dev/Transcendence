using Camille.RiotGames;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.Server;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Data.Models.LoL.Static;
using Transcendence.Data.Models.Service;
using Transcendence.Data.Repositories.Implementations;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class TimelineDiscoveryTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public async Task ReplaysProductionEligibilityAndProtectsQueuedWorkAcrossSweeps()
    {
        await using var db = await IsolatedDatabaseAsync();
        try
        {
            var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "../../../../../tests/Transcendence.IntegrationTests/Fixtures/timeline-discovery-2026-12-07.csv"));
            var archive = new MatchArchiveChunk { Id = Guid.NewGuid(), Patch = "16.22", RelativePath = "test", CreatedAtUtc = DateTime.UtcNow };
            db.Add(archive);
            var expected = new HashSet<string>();
            var captured = 0;
            foreach (var line in File.ReadLines(source).Skip(1))
            {
                var f = line.Split(',').Select(int.Parse).ToArray();
                for (var n = 0; n < f[11]; n++)
                {
                    var match = AddMatch(db, ++captured, f[0] == 1 ? "16.23" : "16.22", DateTime.UtcNow.AddHours(-2));
                    match.QueueId = f[1];
                    match.QueueType = f[2] == 1 ? "420" : null;
                    match.Status = (FetchStatus)f[3];
                    match.Duration = f[4];
                    if (f[5] >= 0)
                        db.Add(new MatchTimelineFetchState { Match = match, MatchId = match.Id, Status = (MatchTimelineFetchStatus)f[5],
                            SchemaVersion = f[6], LastAttemptAtUtc = DateTime.UtcNow.AddMinutes(f[7] == 1 ? -5 : -120) });
                    if (f[8] == 1) AddAnchor(db, match);
                    if (f[9] == 1) db.Add(new CoachingTimelinePayload { MatchId = match.Id, CaptureVersion = 1, CapturedAtUtc = DateTime.UtcNow });
                    if (f[10] == 1) db.Add(new MatchArchiveEntry { Chunk = archive, MatchId = match.Id });
                    if (f[3] == 1 && (f[1] == 420 || f[1] == 0 && f[2] == 1) && f[4] > 0 && f[5] != 3 && f[10] == 0
                        && (f[8] == 0 || f[5] == 1 && f[6] < 2 || f[9] == 0) && f[7] == 0)
                        expected.Add(match.MatchId!);
                }
            }
            await db.SaveChangesAsync();
            var queue = new QueueClient();
            var options = new TimelineIngestionOptions { BackfillCurrentPatchOnly = false, BackfillBatchSize = 32, BackfillMaxEnqueuesPerRun = 4 };
            for (var i = 0; i < 10; i++) await FeedAsync(db, queue, options);
            captured.Should().Be(144);
            expected.Should().HaveCount(16);
            queue.Jobs.Select(j => (string)j.Args[0]!).Should().BeEquivalentTo(expected);
            queue.Jobs.Should().OnlyContain(j => j.Method.Name == nameof(MatchTimelineIngestionJob.IngestMatchTimelineAsync));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [Fact]
    public async Task EmptyPagesAdvanceAndLateArrivalsAndUpgradesShareOneQueueSlot()
    {
        await using var db = await IsolatedDatabaseAsync();
        try
        {
            db.Add(new Patch { Version = "1.1", ReleaseDate = DateTime.UtcNow, IsActive = true });
            var old = AddMatch(db, 10, "1.1", DateTime.UtcNow.AddDays(-3));
            old.QueueId = 0;
            old.QueueType = "420";
            old.Duration = 90;
            AddAnchor(db, old);
            db.Add(new MatchTimelineFetchState { MatchId = old.Id, Match = old, Status = MatchTimelineFetchStatus.Success, SchemaVersion = 1 });
            for (var i = 0; i < 13; i++)
                AddMatch(db, 20 + i, "1.1", DateTime.UtcNow.AddDays(-2)).QueueId = 450;
            await db.SaveChangesAsync();
            var options = new TimelineIngestionOptions { CaptureCoachingTimeline = false, BackfillBatchSize = 1, BackfillMaxEnqueuesPerRun = 1 };
            var queue = new QueueClient();
            await FeedAsync(db, queue, options, detailed: false);
            var cursor = await db.Set<TimelineDiscoveryCursor>().AsNoTracking().SingleAsync(c => !c.Fresh);
            cursor.LastMatchDate.Should().Be(29);
            for (var i = 0; i < 4; i++) await FeedAsync(db, queue, options, detailed: false);
            queue.Jobs.Should().BeEmpty();
            var recent = AddMatch(db, 1, "1.1", DateTime.UtcNow);
            await db.SaveChangesAsync();
            for (var i = 0; i < 6; i++) await FeedAsync(db, queue, options);
            queue.Jobs.Select(j => (string)j.Args[0]!).Should().Equal(recent.MatchId!, old.MatchId!);
            await db.Patches.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, false));
            db.Add(new Patch { Version = "1.2", ReleaseDate = DateTime.UtcNow, IsActive = true });
            var next = AddMatch(db, 2, "1.2", DateTime.UtcNow);
            await db.SaveChangesAsync();
            await FeedAsync(db, queue, options);
            queue.Jobs.Last().Args[0].Should().Be(next.MatchId);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [Fact]
    public async Task PressureAndExclusiveMaintenanceLimitSourcePagesBeforeDispatch()
    {
        await using var db = await IsolatedDatabaseAsync();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var firstFetch = DateTime.UtcNow.AddMinutes(-20);
            var matches = Enumerable.Range(1, 12).Select(i => AddMatch(db, i, "1.1", firstFetch.AddSeconds(i))).ToArray();
            foreach (var match in matches) match.QueueId = 450;
            await db.SaveChangesAsync();
            foreach (var file in new[] { "run.lock", "exclusive.lock" }) File.Create(Path.Combine(directory.FullName, file)).Dispose();
            using var archiveTelemetry = new MatchArchiveTelemetry();
            var storage = new StorageMaintenanceSliceGate(Options.Create(new MatchArchiveOptions { Enabled = true,
                MaintenanceDirectory = directory.FullName }), archiveTelemetry);
            using var pressureTelemetry = new AnalyticsPressureTelemetry();
            var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
            var queue = new QueueClient();
            var options = new TimelineIngestionOptions { BackfillCurrentPatchOnly = false, BackfillBatchSize = 1 };
            async Task FeedAtLatencyAsync(int milliseconds)
            {
                await cache.SetStringAsync(ForegroundLatencySample.CacheKey, System.Text.Json.JsonSerializer.Serialize(
                    new ForegroundLatencySample(DateTimeOffset.UtcNow, 100, milliseconds)));
                var pressure = new AnalyticsPressureGate(db, cache, Options.Create(new AnalyticsPressureOptions { IoPressureFile = "" }), pressureTelemetry);
                await FeedAsync(db, queue, options, pressure: pressure, storage: storage);
            }
            var cursors = db.Set<TimelineDiscoveryCursor>().AsNoTracking();
            await FeedAtLatencyAsync(3000);
            (await cursors.AnyAsync()).Should().BeFalse();
            using (var exclusive = await ArchiveMaintenanceLease.AcquireExclusiveAsync(directory.FullName, TimeSpan.Zero, default))
            {
                exclusive.Should().NotBeNull();
                await FeedAtLatencyAsync(100);
                (await cursors.AnyAsync()).Should().BeFalse();
            }
            await FeedAtLatencyAsync(1500);
            (await cursors.SingleAsync(c => c.Fresh)).LastId.Should().Be(matches[0].Id);
            (await cursors.SingleAsync(c => !c.Fresh)).LastId.Should().Be(matches[11].Id);
            await FeedAtLatencyAsync(100);
            (await cursors.SingleAsync(c => c.Fresh)).LastId.Should().Be(matches[4].Id);
            (await cursors.SingleAsync(c => !c.Fresh)).LastId.Should().Be(matches[7].Id);
            queue.Jobs.Should().BeEmpty();
        }
        finally
        {
            directory.Delete(true);
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task AnInterruptedDispatchRecoversWithoutDoubleFetchingOrIgnoringCooldown()
    {
        await using var db = await IsolatedDatabaseAsync();
        try
        {
            var match = AddMatch(db, 100, "1.1", DateTime.UtcNow);
            var state = new MatchTimelineFetchState { MatchId = match.Id, Match = match, LastAttemptAtUtc = DateTime.UtcNow };
            db.Add(state);
            await db.SaveChangesAsync();
            var options = new TimelineIngestionOptions { BackfillCurrentPatchOnly = false, BackfillMaxEnqueuesPerRun = 1, BackfillReattemptCooldownMinutes = 60 };
            var storageOptions = new PostgreSqlStorageOptions();
            var storage = new PostgreSqlStorage(new NpgsqlConnectionFactory(db.Database.GetConnectionString()!, storageOptions), storageOptions);
            fixture.Factory.Services.GetRequiredService<IBackgroundJobClientV2>().Should().NotBeNull();
            var client = new BackgroundJobClient(storage);
            var queue = new QueueClient(client);
            await FeedAsync(db, queue, options);
            queue.Jobs.Should().BeEmpty();
            var pending = db.Set<TimelineDiscoveryWork>();
            (await pending.SingleAsync()).DueAtUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(55));
            await db.MatchTimelineFetchStates.ExecuteUpdateAsync(s => s.SetProperty(w => w.LastAttemptAtUtc, DateTime.UtcNow.AddHours(-2)));
            await pending.ExecuteUpdateAsync(s => s.SetProperty(w => w.DueAtUtc, DateTime.UtcNow.AddMinutes(-1)));
            queue.FailNext = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => FeedAsync(db, queue, options));
            await FeedAsync(db, queue, options, depth: 250);
            queue.Jobs.Should().BeEmpty();
            await FeedAsync(db, queue, options);
            var first = queue.JobIds.Single();
            await pending.ExecuteUpdateAsync(s => s.SetProperty(w => w.DueAtUtc, DateTime.UtcNow.AddMinutes(-1)));
            await FeedAsync(db, queue, options);
            var second = queue.JobIds.Last();
            second.Should().NotBe(first);
            var gate = new UnavailableRateGate();
            var riot = RiotGamesApi.NewInstance(new RiotGamesApiConfig.Builder("unused") { ApiUrl = "http://127.0.0.1:1", Retries = 0 }.Build());
            var ingest = new MatchTimelineIngestionJob(db, new LeagueRiotApiContext(riot), queue, gate,
                Options.Create(options), Options.Create(new BuildLabOptions { Enabled = true }), NullLogger<MatchTimelineIngestionJob>.Instance);
            var activator = new IngestionActivator(ingest);
            var candidate = new BackgroundJobPerformer(JobFilterProviders.Providers, activator);
            using var connection = storage.GetConnection();
            void Perform(string jobId, BackgroundJobPerformer worker)
            {
                var stored = connection.GetJobData(jobId);
                stored.Job.Type.Should().Be(typeof(MatchTimelineIngestionJob));
                stored.Job.Method.Name.Should().Be("IngestMatchTimelineAsync");
                stored.Job.Method.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(string), typeof(CancellationToken));
                stored.Job.Args[0].Should().Be(match.MatchId);
                var job = new BackgroundJob(jobId, stored.Job, stored.CreatedAt, stored.ParametersSnapshot);
                worker.Perform(new PerformContext(storage, connection, job, new JobCancellationToken(false)));
            }
            Perform(first, candidate);
            Perform(second, candidate);
            Perform(second, candidate);
            gate.Calls.Should().Be(1);
            (await pending.AsNoTracking().SingleAsync()).DueAtUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(55));
            Perform(first, new BackgroundJobPerformer(new JobFilterCollection(), activator));
            var prior = client.Enqueue<MatchTimelineIngestionJob>(j => j.IngestMatchTimelineAsync(match.MatchId!, CancellationToken.None));
            Perform(prior, candidate);
            gate.Calls.Should().Be(3);
            await db.MatchTimelineFetchStates.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, MatchTimelineFetchStatus.PermanentlyFailed));
            await pending.ExecuteUpdateAsync(s => s.SetProperty(w => w.DueAtUtc, DateTime.UtcNow.AddMinutes(-1)));
            await FeedAsync(db, queue, options);
            (await pending.AnyAsync()).Should().BeFalse();
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private async Task<TranscendenceContext> IsolatedDatabaseAsync()
    {
        var connection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = $"timeline_{Guid.NewGuid():N}", Pooling = false };
        var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>()
            .UseNpgsql(connection.ConnectionString, p => p.MigrationsAssembly("Transcendence.Service")).Options);
        await db.Database.MigrateAsync();
        return db;
    }

    private static Match AddMatch(TranscendenceContext db, long date, string patch, DateTime fetched)
    {
        var id = Guid.NewGuid();
        var match = new Match { Id = id, MatchId = $"NA1_{id:N}", MatchDate = date, QueueId = 420, Patch = patch,
            Duration = 1800, Status = FetchStatus.Success, FetchedAt = fetched };
        db.Add(match);
        return match;
    }

    private static void AddAnchor(TranscendenceContext db, Match match) => db.Add(new MatchParticipantTimelineSnapshot
        { Match = match, MatchId = match.Id, ParticipantId = 1, MinuteMark = 15, DerivedAtUtc = DateTime.UtcNow });

    private static Task FeedAsync(TranscendenceContext db, QueueClient queue, TimelineIngestionOptions options, bool detailed = true, int depth = 0,
        IAnalyticsPressureGate? pressure = null, IStorageMaintenanceSliceGate? storage = null)
    {
        db.ChangeTracker.Clear();
        return new MatchTimelineBackfillJob(db, queue, Options.Create(options), Options.Create(new ChampionAnalyticsIngestionJobOptions()),
            new RefreshLockRepository(db), NullLogger<MatchTimelineBackfillJob>.Instance, new Depth(depth),
            Options.Create(new BuildLabOptions { Enabled = detailed }), pressure, storage).ExecuteAsync();
    }

    private sealed class IngestionActivator(MatchTimelineIngestionJob job) : JobActivator
    {
        public override object ActivateJob(Type jobType) => jobType == typeof(MatchTimelineIngestionJob) ? job : throw new NotSupportedException();
    }

    private sealed class QueueClient(IBackgroundJobClientV2? client = null) : IBackgroundJobClientV2
    {
        public List<Job> Jobs { get; } = [];
        public List<string> JobIds { get; } = [];
        public JobStorage Storage => client?.Storage ?? throw new NotSupportedException();
        public bool FailNext { get; set; }
        public string Create(Job job, IState state) => Create(job, state, new Dictionary<string, object>());
        public string Create(Job job, IState state, IDictionary<string, object> parameters)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("Queue unavailable");
            }
            Jobs.Add(job);
            var id = client?.Create(job, state, parameters) ?? Jobs.Count.ToString();
            JobIds.Add(id);
            return id;
        }
        public bool ChangeState(string jobId, IState state, string? expectedState) => throw new NotSupportedException();
    }

    private sealed class Depth(int count) : IQueueDepthProbe { public long GetEnqueuedCount(string queue) => count; }
    private sealed class UnavailableRateGate : IRiotRateGate
    {
        public int Calls { get; private set; }
        public Task<bool> AcquireAsync(string routingKey, CancellationToken ct = default) { Calls++; return Task.FromResult(false); }
        public void Pause(string routingKey, TimeSpan retryAfter) => throw new NotSupportedException();
    }
}
