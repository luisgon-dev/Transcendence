using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal sealed class HistoricalProjectionLock(TranscendenceContext? db, string resource) : IAsyncDisposable
{
    internal const string Facts = "transcendence-historical-analytics-v1";
    internal const string Archive = "transcendence-historical-archive-v1";
    internal const string Coaching = "transcendence:coaching-facts";

    internal static async Task<HistoricalProjectionLock?> AcquireAsync(TranscendenceContext db, string resource, CancellationToken ct, bool wait = true)
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) != true)
            return new HistoricalProjectionLock(null, resource);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = Command(db, resource, wait ? "pg_advisory_lock" : "pg_try_advisory_lock", db.Database.GetCommandTimeout() ?? 30);
            if (wait)
                await command.ExecuteNonQueryAsync(ct);
            else if (await command.ExecuteScalarAsync(ct) is not true)
            {
                await db.Database.CloseConnectionAsync();
                return null;
            }
            return new HistoricalProjectionLock(db, resource);
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    private static DbCommand Command(TranscendenceContext db, string resource, string function, int timeout)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT {function}(hashtextextended(@resource, 0))";
        command.CommandTimeout = timeout;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "resource";
        parameter.Value = resource;
        command.Parameters.Add(parameter);
        return command;
    }

    public async ValueTask DisposeAsync()
    {
        if (db is null) return;
        try
        {
            if (db.Database.GetDbConnection().State == ConnectionState.Open)
            {
                await using var command = Command(db, resource, "pg_advisory_unlock", 5);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
