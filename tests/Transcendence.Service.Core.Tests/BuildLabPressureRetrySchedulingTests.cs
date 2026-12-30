using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs;

namespace Transcendence.Service.Core.Tests;

public sealed class BuildLabPressureRetrySchedulingTests
{
    [Theory]
    [InlineData(60, true)]
    [InlineData(10, false)]
    public async Task HistoricalTickSchedulesOnlyWithinOriginalWindow(int secondsLeft, bool shouldSchedule)
    {
        var start = DateTime.UtcNow;
        var retry = new BuildLabBackfillRetry("16.22", 437, 128000000ul, start.AddSeconds(secondsLeft));
        var deferred = new BuildLabRefreshResult([retry.Patch], 63, 100, 0, PressureDeferred: true, Retry: retry);
        var refresher = new Mock<IBuildLabStatsRefresher>(MockBehavior.Strict);
        refresher.Setup(x => x.RefreshAsync(AnalyticsProjectionMode.Backfill, default)).ReturnsAsync(deferred);
        var jobs = new Mock<IBackgroundJobClient>();
        using var telemetry = new BuildLabTelemetry();
        await using var db = new TranscendenceContext(new DbContextOptionsBuilder<TranscendenceContext>().UseSqlite("Data Source=:memory:").Options);
        var job = new RefreshBuildLabStatsJob(db, refresher.Object, Options.Create(new BuildLabOptions { Enabled = true }),
            telemetry, NullLogger<RefreshBuildLabStatsJob>.Instance, jobs.Object);

        await job.ExecuteBackfillAsync(default);

        if (!shouldSchedule)
        {
            jobs.VerifyNoOtherCalls();
            return;
        }
        var create = jobs.Invocations.Should().ContainSingle().Subject;
        var scheduled = create.Arguments[0].Should().BeOfType<Job>().Subject;
        scheduled.Method.Name.Should().Be(nameof(RefreshBuildLabStatsJob.RetryBackfillPageAsync));
        scheduled.Args[0].Should().Be(retry);
        var enqueueAt = create.Arguments[1].Should().BeOfType<ScheduledState>().Subject.EnqueueAt;
        enqueueAt.Should().BeOnOrAfter(start.AddSeconds(15)).And.BeOnOrBefore(DateTime.UtcNow.AddSeconds(30));
    }
}
