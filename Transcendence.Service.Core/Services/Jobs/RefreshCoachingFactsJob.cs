using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Coaching;

namespace Transcendence.Service.Core.Services.Jobs;

[AutomaticRetry(Attempts = 0)]
[Transcendence.Service.Core.Services.Operations.StorageMaintenanceWork]
public sealed class RefreshCoachingFactsJob(TranscendenceContext db, CoachingFactMaterializer materializer,
    IOptions<CoachingOptions> options, CoachingTelemetry telemetry, ILogger<RefreshCoachingFactsJob> logger)
{
    [Queue(HangfireQueues.AnalyticsBatch)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) { telemetry.Record("skipped"); return; }
        var postgres = db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var acquired = false;
        if (postgres) await db.Database.OpenConnectionAsync(ct);
        try
        {
            if (postgres)
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended('transcendence:coaching-facts', 0))";
                if (await command.ExecuteScalarAsync(ct) is not true) { telemetry.Record("skipped"); return; }
                acquired = true;
            }
            var result = await materializer.RefreshAsync(ct);
            var dirtyAt = await db.Set<CoachingBenchmarkWork>().AsNoTracking().OrderBy(x => x.DirtyAtUtc)
                .Select(x => (DateTime?)x.DirtyAtUtc).FirstOrDefaultAsync(ct);
            telemetry.Success(result, dirtyAt);
            logger.LogInformation("Coaching refresh considered {Matches} source matches; wrote {Facts} facts and published {Benchmarks} benchmark scopes.",
                result.Matches, result.FactRows, result.Benchmarks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            telemetry.Record("error");
            throw;
        }
        finally
        {
            try
            {
                if (acquired)
                {
                    await using var command = db.Database.GetDbConnection().CreateCommand();
                    command.CommandText = "SELECT pg_advisory_unlock(hashtextextended('transcendence:coaching-facts', 0))";
                    await command.ExecuteScalarAsync(CancellationToken.None);
                }
            }
            finally { if (postgres) await db.Database.CloseConnectionAsync(); }
        }
    }
}
