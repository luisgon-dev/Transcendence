using System.Reflection;
using FluentAssertions;
using Hangfire;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Tests;

// Cache refreshes and heavy batch work have separate reserved worker pools.
public class AnalyticsLaneIsolationTests
{
    [Fact]
    public void PatchKickoff_SharesTheTabularQueueLockAndStorageGate()
    {
        var type = typeof(RefreshPrecomputedAnalyticsJob);
        var kickoff = type.GetMethod(nameof(RefreshPrecomputedAnalyticsJob.ExecuteForPatchAsync))!;
        kickoff.GetCustomAttribute<QueueAttribute>()!.Queue.Should().Be(HangfireQueues.AnalyticsBatch);
        type.GetCustomAttribute<DisableConcurrentExecutionAttribute>()!.Resource.Should().Be("RefreshPrecomputedAnalyticsJob.ExecuteAsync");
        type.GetCustomAttribute<StorageMaintenanceWorkAttribute>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(typeof(RefreshPrecomputedAnalyticsJob), HangfireQueues.AnalyticsBatch)]
    [InlineData(typeof(RefreshChampionBuildSnapshotsJob), HangfireQueues.AnalyticsBatch)]
    [InlineData(typeof(RefreshChampionMatchupsJob), HangfireQueues.AnalyticsBatch)]
    [InlineData(typeof(RefreshProAnalyticsJob), HangfireQueues.AnalyticsWarm)]
    [InlineData(typeof(RefreshBuildResourceAnalyticsJob), HangfireQueues.AnalyticsBatch)]
    [InlineData(typeof(WarmDefaultChampionProfilesJob), HangfireQueues.AnalyticsWarm)]
    [InlineData(typeof(RefreshDatasetStatsJob), HangfireQueues.AnalyticsWarm)]
    [InlineData(typeof(RefreshBuildLabStatsJob), HangfireQueues.AnalyticsBuildLab)]
    [InlineData(typeof(RefreshCoachingFactsJob), HangfireQueues.AnalyticsIncremental)]
    [InlineData(typeof(RefreshHistoricalAnalyticsJob), HangfireQueues.AnalyticsIncremental)]
    [InlineData(typeof(RefreshChampionSynergyFactsJob), HangfireQueues.AnalyticsBatch)]
    [InlineData(typeof(RefreshLeaderboardsJob), HangfireQueues.AnalyticsWarm)]
    public void AnalyticsJob_RunsOnItsReservedLane(Type jobType, string expectedQueue)
    {
        var execute = jobType.GetMethod(nameof(WarmDefaultChampionProfilesJob.ExecuteAsync));
        execute.Should().NotBeNull($"{jobType.Name} must expose ExecuteAsync");

        var queue = execute!.GetCustomAttribute<QueueAttribute>();
        queue.Should().NotBeNull(
            $"{jobType.Name}.ExecuteAsync must carry [Queue(AnalyticsWarm)] so it runs on the dedicated, " +
            "rate-limit-free analytics pool and never queues behind Riot-throttled jobs");
        queue!.Queue.Should().Be(expectedQueue);
    }

    [Theory]
    [InlineData(typeof(WarmDefaultChampionProfilesJob))]
    [InlineData(typeof(RefreshChampionAnalyticsJob))]
    [InlineData(typeof(RefreshProAnalyticsJob))]
    public void WarmJobsReleaseStorageBetweenSlices(Type jobType) =>
        jobType.GetCustomAttribute<StorageMaintenanceWorkAttribute>()!.SliceManaged.Should().BeTrue();

    [Theory]
    [InlineData(typeof(RefreshCoachingFactsJob), nameof(RefreshCoachingFactsJob.ExecuteBackfillAsync), HangfireQueues.AnalyticsBackfill)]
    [InlineData(typeof(RefreshHistoricalAnalyticsJob), nameof(RefreshHistoricalAnalyticsJob.ExecuteBackfillAsync), HangfireQueues.AnalyticsBackfill)]
    [InlineData(typeof(RefreshHistoricalAnalyticsJob), nameof(RefreshHistoricalAnalyticsJob.ExecuteArchiveAsync), HangfireQueues.AnalyticsArchiveReplay)]
    [InlineData(typeof(RefreshBuildLabStatsJob), nameof(RefreshBuildLabStatsJob.ExecuteBackfillAsync), HangfireQueues.AnalyticsBuildLab)]
    [InlineData(typeof(RefreshBuildLabStatsJob), nameof(RefreshBuildLabStatsJob.RetryBackfillPageAsync), HangfireQueues.AnalyticsBuildLab)]
    public void DiscretionaryAnalyticsModes_HaveReservedLanesAndCoalescing(Type jobType, string method, string expectedQueue)
    {
        var execute = jobType.GetMethod(method)!;
        execute.GetCustomAttribute<QueueAttribute>()!.Queue.Should().Be(expectedQueue);
        execute.GetCustomAttribute<CoalesceAnalyticsRunAttribute>().Should().NotBeNull();
        jobType.GetCustomAttribute<StorageMaintenanceWorkAttribute>().Should().NotBeNull();
    }
}
