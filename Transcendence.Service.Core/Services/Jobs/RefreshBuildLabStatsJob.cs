using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.Diagnostics;

namespace Transcendence.Service.Core.Services.Jobs;

/// <summary>
/// Tops up the Build Lab stats with matches counted since the last run. Each run is bounded by
/// <see cref="BuildLabOptions.MaxMatchesPerRun"/>, so a fresh patch backfills across several runs.
/// </summary>
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork(SliceManaged = true)]
public sealed class RefreshBuildLabStatsJob(
    TranscendenceContext db,
    IBuildLabStatsRefresher refresher,
    IOptions<BuildLabOptions> options,
    BuildLabTelemetry telemetry,
    ILogger<RefreshBuildLabStatsJob> logger,
    IBackgroundJobClient jobs,
    AnalyticsProjectionTelemetry? projectionTelemetry = null,
    Transcendence.Service.Core.Services.Analytics.Implementations.BuildLabGlobalSnapshots? globalSnapshots = null)
{
    private const string ExecutionLockResource = "transcendence:build-lab-refresh";

    [Queue(HangfireQueues.AnalyticsBuildLab)]
    [AutomaticRetry(Attempts = 0)]
    [CoalesceAnalyticsRun]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        await ExecuteModeAsync(AnalyticsProjectionMode.Incremental, ct);
        if (globalSnapshots == null || !options.Value.Enabled || ct.IsCancellationRequested)
            return;

        // Refresh global Build Lab snapshots after releasing the counting advisory lock so
        // prewarming popular champions never delays incremental or backfill counting.
        try
        {
            var refreshed = await globalSnapshots.RefreshAsync(ct);
            if (refreshed > 0)
                logger.LogInformation("Refreshed {Count} global Build Lab snapshots.", refreshed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Global Build Lab snapshot refresh failed; previous snapshots remain intact.");
        }
    }

    [Queue(HangfireQueues.AnalyticsBuildLab)]
    [AutomaticRetry(Attempts = 0)]
    [CoalesceAnalyticsRun]
    public async Task ExecuteBackfillAsync(CancellationToken ct)
    {
        var result = await ExecuteModeAsync(AnalyticsProjectionMode.Backfill, ct);
        if (result?.Retry is not { } retry) return;
        var retryAtUtc = DateTime.UtcNow.AddSeconds(Random.Shared.Next(15, 31));
        if (retryAtUtc >= retry.DeadlineUtc) return;

        ct.ThrowIfCancellationRequested();
        var jobId = jobs.Schedule<RefreshBuildLabStatsJob>(job => job.RetryBackfillPageAsync(retry, CancellationToken.None),
            new DateTimeOffset(retryAtUtc));
        if (jobId != null)
            logger.LogInformation("Scheduled Build Lab pressure retry for patch {Patch} at {RetryAtUtc} before {DeadlineUtc}.",
                retry.Patch, retryAtUtc, retry.DeadlineUtc);
    }

    [Queue(HangfireQueues.AnalyticsBuildLab)]
    [AutomaticRetry(Attempts = 0)]
    [CoalesceAnalyticsRun]
    public async Task RetryBackfillPageAsync(BuildLabBackfillRetry retry, CancellationToken ct)
    {
        if (!options.Value.RetryBackfillOnPressure) return;
        var remaining = retry.DeadlineUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            logger.LogInformation("Build Lab pressure retry expired before starting for patch {Patch}.", retry.Patch);
            return;
        }
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(remaining);
        try
        {
            var result = await ExecuteModeAsync(AnalyticsProjectionMode.Backfill, window.Token, retry);
            telemetry.RecordPressureRetryMatches(result?.MatchesCounted ?? 0);
            logger.LogInformation("Build Lab pressure retry for patch {Patch} counted {Matches} matches.", retry.Patch, result?.MatchesCounted ?? 0);
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Build Lab pressure retry reached its deadline for patch {Patch}.", retry.Patch);
        }
    }

    private async Task<BuildLabRefreshResult?> ExecuteModeAsync(AnalyticsProjectionMode mode, CancellationToken ct, BuildLabBackfillRetry? retry = null)
    {
        if (!options.Value.Enabled)
        {
            telemetry.RecordRun("skipped");
            projectionTelemetry?.Record("buildlab", mode, 0, "disabled");
            return null;
        }

        var acquired = await TryAcquireLockAsync(ct);
        if (!acquired)
        {
            logger.LogInformation("Build Lab refresh skipped: another refresh is already running.");
            telemetry.RecordRun("skipped");
            projectionTelemetry?.Record("buildlab", mode, 0, "locked");
            return null;
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var result = retry == null
                ? await refresher.RefreshAsync(mode, ct)
                : await refresher.RetryBackfillPageAsync(retry, ct);
            telemetry.RecordMatchesCounted(result.MatchesCounted);
            var completedOrMadeProgress = result.MatchesCounted > 0 || retry == null && !result.PressureDeferred && !result.BatchTimeoutDeferred && !result.StorageDeferred;
            telemetry.RecordResult(result.Backlog, result.BacklogSampledAtUtc, completedOrMadeProgress);
            telemetry.RecordRun(completedOrMadeProgress ? "success" : "skipped");
            var outcome = result.StorageDeferred ? "storage_deferred" : result.BatchTimeoutDeferred ? "batch_timeout"
                : result.PressureDeferred ? "deferred" : completedOrMadeProgress ? "success" : "skipped";
            projectionTelemetry?.Record("buildlab", mode, result.MatchesCounted, outcome);
            logger.LogInformation(
                "Build Lab {Mode} refresh counted {Matches} matches into {Rows} stat rows in {ElapsedMs}ms across patches {Patches}; backlog sample {Backlog} as of {SampledAt}.",
                mode,
                result.MatchesCounted,
                result.StatRowsWritten,
                stopwatch.ElapsedMilliseconds,
                string.Join(",", result.Patches),
                result.BacklogSampledAtUtc is not null ? result.Backlog : (long?)null,
                result.BacklogSampledAtUtc);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            telemetry.RecordRun("error");
            projectionTelemetry?.Record("buildlab", mode, 0, "error");
            throw;
        }
        finally
        {
            await ReleaseLockAsync();
        }
    }

    private bool UsesPostgres =>
        string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal);

    // Held on the context's own connection for the whole run, so it is released with the session if the
    // worker dies mid-run and never needs a timeout.
    private async Task<bool> TryAcquireLockAsync(CancellationToken ct)
    {
        if (!UsesPostgres)
            return true;
        await db.Database.OpenConnectionAsync(ct);
        var acquired = false;
        try
        {
            await using var command = LockCommand("SELECT pg_try_advisory_lock(hashtextextended(@resource, 0));");
            acquired = await command.ExecuteScalarAsync(ct) is true;
            return acquired;
        }
        finally
        {
            if (!acquired) await db.Database.CloseConnectionAsync();
        }
    }

    private async Task ReleaseLockAsync()
    {
        if (!UsesPostgres)
            return;
        try
        {
            await using var command = LockCommand("SELECT pg_advisory_unlock(hashtextextended(@resource, 0));");
            await command.ExecuteScalarAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to release the Build Lab refresh advisory lock.");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private DbCommand LockCommand(string sql)
    {
        var connection = db.Database.GetDbConnection();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "resource";
        parameter.Value = ExecutionLockResource;
        command.Parameters.Add(parameter);
        return command;
    }
}
