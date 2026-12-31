using Camille.Enums;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.States;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Transcendence.Service.Core.Services.Extensions;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Jobs.Configuration;
using Transcendence.Service.Core.Services.Jobs.Interfaces;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.IntegrationTests;

/// <summary>
/// The queue a job lands in is decided by Hangfire at enqueue time (the recurring job's queue, then any
/// <c>[Queue]</c> filter), so reading attributes alone does not prove routing. These tests register the
/// worker's real recurring-job set against real Hangfire storage on Postgres, trigger every job, and
/// read back where each one was enqueued. <c>pro-roster-discovery</c> sat on an unserved
/// <c>maintenance</c> queue from 2026-07-23 to 2026-09-30, accepted and never run.
/// </summary>
[Collection(PostgresIntegrationCollection.Name)]
public sealed class HangfireQueueRoutingPostgresTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public void Every_recurring_job_is_enqueued_on_a_served_queue()
    {
        var storage = CreateStorage();
        var manager = new RecurringJobManager(storage);
        // Disabled jobs are routed too: a profile can turn any of them on. Retired IDs exist only so
        // startup can remove them, and refuse registration.
        string[] retired =
        [
            WorkerRecurringJobPolicy.RetiredCreateBuildLabGenerationJobId,
            WorkerRecurringJobPolicy.RetiredPromoteBuildLabGenerationJobId
        ];
        var descriptors = new WorkerRecurringJobPolicy(Options.Create(new WorkerSchedulingProfileOptions()))
            .BuildDescriptors(new WorkerJobScheduleOptions())
            .Where(descriptor => !retired.Contains(descriptor.JobId))
            .ToList();

        foreach (var descriptor in descriptors)
        {
            descriptor.Apply(manager);
            manager.Trigger(descriptor.JobId);
        }

        var queues = storage.GetMonitoringApi().Queues()
            .Where(queue => queue.Length > 0)
            .ToDictionary(queue => queue.Name, queue => queue.Length);

        queues.Values.Sum().Should().Be(descriptors.Count, "each recurring job was triggered once");
        queues.Keys.Should().OnlyContain(queue => HangfireQueues.Served.Contains(queue),
            "a job on a queue no worker pool serves is enqueued and never runs");
        storage.GetMonitoringApi().FindUnservedQueueBacklog(HangfireQueues.Served).Should().BeEmpty();
    }

    [Fact]
    public void Ranked_and_sampled_refreshes_share_the_discovery_pool_and_preserve_their_scope()
    {
        var storage = CreateStorage();
        var client = new BackgroundJobClient(storage);
        var ranked = client.Enqueue<ISummonerRefreshJob>(job =>
            job.RefreshForAnalytics("player", "NA1", PlatformRoute.NA1, "rank-lock", 1L, "16.24", false, default));
        var sample = client.Enqueue<ISummonerRefreshJob>(job =>
            job.RefreshWithQueueSample("player", "NA1", PlatformRoute.NA1, "sample-lock", 1L, "16.24", 1710, default));

        storage.GetMonitoringApi().Queues().Single(q => q.Name == HangfireQueues.Discovery).Length.Should().Be(2);
        using var connection = storage.GetConnection();
        connection.GetJobData(ranked).Job.Args[6].Should().Be(false);
        connection.GetJobData(sample).Job.Args[6].Should().Be(1710);
    }

    [Fact]
    public void Unserved_queue_backlog_reports_only_queues_no_pool_serves()
    {
        var storage = CreateStorage();
        var client = new BackgroundJobClient(storage);
        client.Create(Job.FromExpression(() => Console.WriteLine("stranded")), new EnqueuedState("maintenance"));
        client.Create(Job.FromExpression(() => Console.WriteLine("stranded")), new EnqueuedState("maintenance"));
        client.Create(Job.FromExpression(() => Console.WriteLine("served")), new EnqueuedState(HangfireQueues.Default));

        storage.GetMonitoringApi().FindUnservedQueueBacklog(HangfireQueues.Served)
            .Should().Equal(new Dictionary<string, long> { ["maintenance"] = 2 });
    }

    [Fact]
    public async Task Legacy_recurring_ticks_drain_only_when_a_newer_run_of_the_same_schedule_exists()
    {
        var schema = $"hangfire_resume_{Guid.NewGuid():N}"[..28];
        var storage = CreateStorage(schema);
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        var tick = Job.FromExpression<RefreshLockLifecycleJob>(job => job.ExecuteAsync(default));
        var prior = client.Create(tick, new EnqueuedState());
        var another = client.Create(tick, new EnqueuedState());
        var latest = client.Create(tick, new EnqueuedState());
        using var connection = storage.GetConnection();
        using (var tx = connection.CreateWriteTransaction())
        {
            tx.SetRangeInHash("recurring-job:cleanup", new Dictionary<string, string> { ["LastJobId"] = latest });
            tx.Commit();
        }
        var filter = new CoalesceAnalyticsRunAttribute { SkipSuperseded = true };
        bool Skip(string id, string schedule)
        {
            connection.SetJobParameter(id, "RecurringJobId", System.Text.Json.JsonSerializer.Serialize(schedule));
            var data = connection.GetJobData(id);
            var job = new BackgroundJob(id, data.Job, data.CreatedAt, data.ParametersSnapshot);
            var context = new PerformingContext(new PerformContext(storage, connection, job, new JobCancellationToken(false)));
            filter.OnPerforming(context);
            return context.Canceled;
        }
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        async Task StartAttempt(string id)
        {
            await using var start = new NpgsqlCommand(
                $"INSERT INTO {schema}.state(jobid,name,createdat,data) VALUES (@id,'Processing',now(),'{{}}')", db);
            start.Parameters.AddWithValue("id", long.Parse(id));
            await start.ExecuteNonQueryAsync();
        }
        await StartAttempt(prior);
        Skip(prior, "").Should().BeFalse();
        Skip(prior, "another").Should().BeFalse();
        Skip(prior, "cleanup").Should().BeTrue();
        Skip(latest, "cleanup").Should().BeFalse();
        await StartAttempt(prior);
        Skip(prior, "cleanup").Should().BeFalse("a deployment interrupted this tick after it started");
        await StartAttempt(another);
        client.ChangeState(latest, new DeletedState()).Should().BeTrue();
        Skip(another, "cleanup").Should().BeFalse();
    }

    [Fact]
    public async Task Queue_cleanup_requires_an_unclaimed_matching_replacement_and_never_removes_manual_or_attempted_ticks()
    {
        var schema = $"hangfire_cleanup_{Guid.NewGuid():N}"[..28];
        var storage = CreateStorage(schema);
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        using var store = storage.GetConnection();
        const string schedule = "refresh-lock-lifecycle-cleanup";
        string Enqueue(bool scheduled = true)
        {
            var id = client.Create(Job.FromExpression<RefreshLockLifecycleJob>(x => x.ExecuteAsync(default)),
                new EnqueuedState(HangfireQueues.RefreshLow));
            if (scheduled)
            {
                store.SetJobParameter(id, "RecurringJobId", System.Text.Json.JsonSerializer.Serialize(schedule));
                store.SetJobParameter(id, "Time", "123");
            }
            return id;
        }
        var old = Enqueue();
        var manual = Enqueue(false);
        var attempted = Enqueue();
        var active = Enqueue();
        var latest = Enqueue();
        using (var tx = store.CreateWriteTransaction())
        {
            tx.SetRangeInHash("recurring-job:" + schedule, new Dictionary<string, string> { ["LastJobId"] = latest });
            tx.Commit();
        }
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        await using var setup = new NpgsqlCommand($"""
            UPDATE {schema}.job SET createdat=now()-interval '1 day' WHERE id <> {long.Parse(latest)};
            INSERT INTO {schema}.state(jobid,name,createdat) VALUES ({long.Parse(attempted)},'Processing',now());
            UPDATE {schema}.jobqueue SET fetchedat=now() WHERE jobid IN ({long.Parse(active)}, {long.Parse(latest)});
            """, db);
        await setup.ExecuteNonQueryAsync();
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts/ops/retire-superseded-ticks.sql"))
            .Replace("hangfire.", schema + ".").Replace(":after_id", "0").Replace(":through_id", "999999999")
            .Replace(":page_size", "100");
        async Task CheckBatch(int expected)
        {
            await using var command = new NpgsqlCommand(sql, db);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            for (var field = 2; field < 5; field++) reader.GetInt64(field).Should().Be(expected);
        }
        await CheckBatch(0);
        await using var unclaim = new NpgsqlCommand($"UPDATE {schema}.jobqueue SET fetchedat=null WHERE jobid={long.Parse(latest)}", db);
        await unclaim.ExecuteNonQueryAsync();
        await CheckBatch(1);
        await CheckBatch(0);
        store.GetJobData(old).State.Should().Be("Deleted");
        foreach (var id in new[] { manual, attempted, active, latest })
            store.GetJobData(id).State.Should().Be("Enqueued");
    }

    [Fact]
    public async Task An_abandoned_initial_state_cannot_suppress_future_ticks()
    {
        var schema = $"hangfire_pending_{Guid.NewGuid():N}"[..28];
        var storage = CreateStorage(schema);
        using var store = storage.GetConnection();
        var client = new BackgroundJobClient(storage);
        var tick = Job.FromExpression<RefreshDatasetStatsJob>(job => job.ExecuteAsync(default));
        var key = $"analytics:pending:{tick.Type.FullName}:{tick.Method.Name}";
        var now = DateTime.UtcNow;
        var incomplete = store.CreateExpiredJob(tick, new Dictionary<string, string>(), now, TimeSpan.FromDays(30));
        using (var tx = store.CreateWriteTransaction())
        {
            tx.SetRangeInHash(key, new Dictionary<string, string> { ["JobId"] = incomplete });
            tx.Commit();
        }

        client.Create(tick, new EnqueuedState()).Should().BeNull("the initial state may still be committing");
        await using var db = new NpgsqlConnection(fixture.ConnectionString);
        await db.OpenAsync();
        async Task Age(string id)
        {
            await using var age = new NpgsqlCommand($"UPDATE {schema}.job SET createdat=now()-interval '1 day' WHERE id=@id", db);
            age.Parameters.AddWithValue("id", long.Parse(id));
            (await age.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await Age(incomplete);
        var next = client.Create(tick, new EnqueuedState());
        next.Should().NotBeNullOrEmpty();
        store.GetAllEntriesFromHash(key)["JobId"].Should().Be(next);
        store.GetJobData(incomplete).State.Should().BeNull();
        await Age(next!);
        client.Create(tick, new EnqueuedState()).Should().BeNull("a real queued tick never expires by age");
        client.ChangeState(next!, new ScheduledState(TimeSpan.FromHours(1)), EnqueuedState.StateName).Should().BeTrue();
        client.Create(tick, new EnqueuedState()).Should().BeNull("a scheduled retry still owns the tick");
    }

    [Fact]
    public void Repeated_maintenance_ticks_keep_only_one_pending_job_per_method()
    {
        var storage = CreateStorage();
        var client = new BackgroundJobClient(storage);
        Job[] ticks =
        [
            Job.FromExpression<RefreshLockLifecycleJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<SummonerMaintenanceJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<RefreshRequestedChampionSectionsJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<WarmDefaultChampionProfilesJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<RefreshDatasetStatsJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<RefreshChampionAnalyticsJob>(x => x.ExecuteAdaptiveAsync(default)),
            Job.FromExpression<RefreshLeaderboardsJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<RefreshProAnalyticsJob>(x => x.ExecuteAsync(default)),
            Job.FromExpression<AddOrUpdateHighEloProfiles>(x => x.Execute(default))
        ];
        foreach (var region in new[] { "NA1", "EUW1" })
            client.Enqueue<AddOrUpdateHighEloProfiles>(x => x.ExecuteForRegionAsync(region, default)).Should().NotBeNullOrEmpty();
        foreach (var tick in ticks)
        {
            var id = client.Create(tick, new EnqueuedState());
            id.Should().NotBeNullOrEmpty();
            client.Create(tick, new EnqueuedState()).Should().BeNull();
            client.ChangeState(id!, new DeletedState(), EnqueuedState.StateName).Should().BeTrue();
            client.Create(tick, new EnqueuedState()).Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public void Analytics_ticks_coalesce_until_their_mode_reaches_a_terminal_state()
    {
        var storage = CreateStorage();
        var client = new BackgroundJobClient(storage);
        var incremental = Job.FromExpression<RefreshCoachingFactsJob>(job => job.ExecuteAsync(CancellationToken.None));
        var backfill = Job.FromExpression<RefreshCoachingFactsJob>(job => job.ExecuteBackfillAsync(CancellationToken.None));
        var first = client.Create(incremental, new EnqueuedState(HangfireQueues.AnalyticsIncremental));
        first.Should().NotBeNullOrEmpty();
        client.Create(incremental, new EnqueuedState(HangfireQueues.AnalyticsIncremental)).Should().BeNull();
        client.Create(backfill, new EnqueuedState(HangfireQueues.AnalyticsBackfill)).Should().NotBeNullOrEmpty();
        client.Create(backfill, new EnqueuedState(HangfireQueues.AnalyticsBackfill)).Should().BeNull();
        client.ChangeState(first!, new DeletedState(), EnqueuedState.StateName).Should().BeTrue();
        client.Create(incremental, new EnqueuedState(HangfireQueues.AnalyticsIncremental)).Should().NotBeNullOrEmpty();
        storage.GetMonitoringApi().Queues().Single(q => q.Name == HangfireQueues.AnalyticsBackfill).Length.Should().Be(1);
    }

    [Fact]
    public async Task Tabular_publication_waits_off_queue_for_maintenance_and_only_retries_contention()
    {
        var storage = CreateStorage();
        var directory = Directory.CreateTempSubdirectory("tabular-lease-");
        var run = Path.Combine(directory.FullName, "run.lock");
        var priority = Path.Combine(directory.FullName, "exclusive.lock");
        try
        {
            File.WriteAllText(run, "");
            File.WriteAllText(priority, "");
            var global = new JobFilterCollection
            {
                new StorageMaintenanceFilter(Options.Create(new MatchArchiveOptions
                {
                    MaintenanceDirectory = directory.FullName, Enabled = true
                }), NullLogger<StorageMaintenanceFilter>.Instance),
                new AutomaticRetryAttribute { Attempts = 1 }
            };
            var filters = new JobFilterProviderCollection { global, new JobFilterAttributeFilterProvider() };
            var client = new BackgroundJobClient(storage, filters);
            using var scope = fixture.Factory.Services.CreateScope();
            using var server = new BackgroundJobServer(new BackgroundJobServerOptions
            {
                Activator = new PublicationActivator(scope.ServiceProvider),
                FilterProvider = filters, WorkerCount = 1, Queues = [HangfireQueues.AnalyticsBatch],
                ShutdownTimeout = TimeSpan.FromSeconds(5)
            }, storage);
            using var connection = storage.GetConnection();

            async Task ExpectState(string id, string state)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (connection.GetStateData(id)?.Name is "Processing" or "Enqueued" && DateTime.UtcNow < deadline)
                    await Task.Delay(50);
                var actual = connection.GetStateData(id);
                actual.Name.Should().Be(state, actual.Reason ?? "the worker must finish the attempt");
            }

            string kickoff;
            using (File.Open(priority, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var hourly = client.Enqueue<RefreshPrecomputedAnalyticsJob>(job => job.ExecuteAsync(CancellationToken.None));
                await ExpectState(hourly, "Scheduled");
                connection.GetJobParameter(hourly, "RetryCount").Should().Be("1");
                client.Enqueue<RefreshPrecomputedAnalyticsJob>(job => job.ExecuteAsync(CancellationToken.None))
                    .Should().BeNull("only one hourly refresh may be pending");
                kickoff = client.Enqueue<RefreshPrecomputedAnalyticsJob>(job => job.ExecuteForPatchAsync("old", CancellationToken.None));
                await ExpectState(kickoff, "Scheduled");
                var frequent = client.Enqueue<RefreshChampionMatchupsJob>(job => job.ExecuteAsync(CancellationToken.None));
                await ExpectState(frequent, "Deleted");
                connection.SetJobParameter(hourly, "RetryCount", "5");
                client.Requeue(hourly, "Scheduled").Should().BeTrue();
                await ExpectState(hourly, "Deleted");
            }

            client.Requeue(kickoff, "Scheduled").Should().BeTrue();
            await ExpectState(kickoff, "Succeeded");
            File.Delete(run);
            var broken = client.Enqueue<RefreshPrecomputedAnalyticsJob>(job => job.ExecuteAsync(CancellationToken.None));
            await ExpectState(broken, "Failed");
            connection.GetJobParameter(broken, "RetryCount").Should().BeNull();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class PublicationActivator(IServiceProvider services) : JobActivator
    {
        public override object ActivateJob(Type jobType) =>
            ActivatorUtilities.CreateInstance(services, jobType,
                Options.Create(new WorkerJobScheduleOptions { EnableRefreshPrecomputedAnalytics = false }));
    }

    // Each test gets its own schema so jobs from one never count toward another's queues.
    private PostgreSqlStorage CreateStorage(string? schema = null)
    {
        GlobalConfiguration.Configuration
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings();

        var options = new PostgreSqlStorageOptions
        {
            SchemaName = schema ?? $"hangfire_routing_{Guid.NewGuid():N}"[..28],
            PrepareSchemaIfNecessary = true
        };
        return new PostgreSqlStorage(new NpgsqlConnectionFactory(fixture.ConnectionString, options), options);
    }
}
