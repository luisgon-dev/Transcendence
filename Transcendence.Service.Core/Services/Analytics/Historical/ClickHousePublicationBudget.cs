using Microsoft.EntityFrameworkCore;
using Transcendence.Data;

namespace Transcendence.Service.Core.Services.Analytics.Historical;

internal static class ClickHousePublicationBudget
{
    public static Task<bool> TryAcquireAsync(TranscendenceContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Partition publication requires an active transaction.");

        return db.Database.SqlQueryRaw<bool>(
            "SELECT pg_try_advisory_xact_lock(1463942901, 17291) AS \"Value\"").SingleAsync(ct);
    }
}
