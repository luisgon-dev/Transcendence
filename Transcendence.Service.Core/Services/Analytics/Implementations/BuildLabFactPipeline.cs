using System.Data;
using System.IO.Compression;
using Microsoft.Extensions.Caching.Hybrid;
using Transcendence.Service.Core.Services.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Analytics.Historical;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

public sealed class BuildLabFactPipeline(TranscendenceContext db, ResearchClickHouse store, HybridCache? cache = null, BuildLabTelemetry? telemetry = null)
{
    private const string ReconcileMode = "FactDiscovery";

    public static Task EnqueueAsync(TranscendenceContext db, string patch, Guid match, DateTime revision, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabMatchFacts" AS f
                ("Patch","MatchId","SourceRevision","Fresh","NeedsCapture","NeedsPublication","Champions")
            VALUES ({patch},{match},{revision},true,true,false,ARRAY[]::integer[])
            ON CONFLICT ("Patch","MatchId") DO UPDATE SET
                "SourceRevision" = greatest(excluded."SourceRevision", f."SourceRevision" + interval '1 microsecond'),
                "Fresh" = true, "NeedsCapture" = true
            """, ct);

    public async Task<int> DiscoverAsync(string patch, CancellationToken ct, bool baseline = false)
    {
        var mode = baseline ? "FactBaseline" : ReconcileMode;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabScanCursors" ("Patch","Mode") VALUES ({patch},{mode})
            ON CONFLICT DO NOTHING
            """, ct);
        var cursor = (await db.Set<BuildLabScanCursor>().FromSql($"""
            SELECT * FROM "BuildLabScanCursors" WHERE "Patch"={patch} AND "Mode"={mode} FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct)).SingleOrDefault();
        if (cursor == null || baseline && cursor.LastCompletedSweepAtUtc.HasValue || cursor.LastCompletedSweepAtUtc > DateTime.UtcNow.AddHours(-12)) return 0;
        var page = await db.Database.SqlQuery<Source>($"""
            WITH page AS MATERIALIZED (
                SELECT "Id","MatchDate" FROM "Matches"
                WHERE "Patch"={patch} AND "Status"=1 AND "Duration">=300
                    AND ("QueueId"=420 OR ("QueueId"=0 AND "QueueType"='420'))
                    AND ("MatchDate","Id")>({cursor.LastMatchDate ?? long.MinValue},{cursor.LastMatchId ?? Guid.Empty})
                ORDER BY "MatchDate","Id" LIMIT 512)
            SELECT p."Id", p."MatchDate", CASE WHEN NOT {baseline} OR EXISTS
                (SELECT 1 FROM "BuildLabProcessedMatches" b WHERE b."MatchId"=p."Id")
                THEN t."LastSuccessAtUtc" END AS "Revision" FROM page p
            LEFT JOIN "MatchTimelineFetchStates" t ON t."MatchId"=p."Id" AND t."Status"=1 AND t."SchemaVersion">=2
            ORDER BY p."MatchDate",p."Id"
            """).ToListAsync(ct);
        var eligible = page.Where(x => x.Revision.HasValue).ToArray();
        if (eligible.Length > 0)
        {
            var ids = eligible.Select(x => x.Id).ToArray();
            var revisions = eligible.Select(x => x.Revision!.Value).ToArray();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BuildLabMatchFacts" AS f
                    ("Patch","MatchId","SourceRevision","Fresh","NeedsCapture","NeedsPublication","Champions")
                SELECT {patch}, id, rev, false, true, false, ARRAY[]::integer[] FROM unnest({ids},{revisions}) AS r(id,rev)
                ORDER BY id ON CONFLICT ("Patch","MatchId") DO UPDATE SET
                    "SourceRevision"=excluded."SourceRevision", "NeedsCapture"=true
                WHERE f."SourceRevision"<excluded."SourceRevision"
                """, ct);
        }
        var finished = page.Count < 512;
        cursor.LastMatchDate = finished ? null : page[^1].MatchDate;
        cursor.LastMatchId = finished ? null : page[^1].Id;
        cursor.LastCompletedSweepAtUtc = finished ? DateTime.UtcNow : null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return page.Count;
    }

    public async Task<int> CaptureAsync(bool fresh, CancellationToken ct, int limit = 48)
    {
        if (telemetry != null) await db.Database.OpenConnectionAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var batch = await db.Set<BuildLabMatchFact>().FromSql($"""
            SELECT * FROM "BuildLabMatchFacts" WHERE "NeedsCapture" AND "Fresh"={fresh}
            ORDER BY "SourceRevision","MatchId" LIMIT {Math.Clamp(limit, 1, 48)} FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (batch.Count == 0) return 0;
        var initialWal = telemetry == null ? 0 : await BackendWalBytesAsync(ct);
        foreach (var group in batch.GroupBy(f => f.Patch))
        {
            var ids = group.Select(f => f.MatchId).ToList();
            var eligible = await db.Matches.IgnoreQueryFilters().AsNoTracking()
                .Where(m => ids.Contains(m.Id) && m.Patch == group.Key && m.Status == FetchStatus.Success &&
                    m.Duration >= 300 && (m.QueueId == 420 || m.QueueId == 0 && m.QueueType == "420") &&
                    m.TimelineFetchState != null && m.TimelineFetchState.SchemaVersion >= 2 && m.TimelineFetchState.LastSuccessAtUtc != null)
                .Select(m => m.Id).ToListAsync(ct);
            var prices = await db.ItemVersions.AsNoTracking().Where(x => x.PatchVersion == group.Key)
                .ToDictionaryAsync(x => x.ItemId, x => x.PriceTotal, ct);
            var captured = await BuildLabFactCapture.ReadAsync(db, eligible, prices, [], ct);
            foreach (var item in group)
            {
                var fact = captured.GetValueOrDefault(item.MatchId);
                if (item.Payload != null)
                {
                    var previous = ReadPayload(item);
                    var oldScopes = Scopes(previous);
                    var newScopes = Scopes(fact);
                    var changed = oldScopes.Keys.Union(newScopes.Keys).Where(key =>
                        previous?.Region != fact?.Region || !oldScopes.TryGetValue(key, out var oldRows) || !newScopes.TryGetValue(key, out var newRows) ||
                        !oldRows.SequenceEqual(newRows));
                    item.ChangedScopes = item.ChangedScopes.Union(changed).Order().ToArray();
                }
                if (fact != null)
                    item.Champions = item.Champions.Union(fact.Decisions.Select(d => d.ChampionId)).Order().ToArray();
                using var payload = new MemoryStream();
                using (var compressor = new BrotliStream(payload, CompressionLevel.Fastest, true))
                    JsonSerializer.Serialize(compressor, fact);
                item.Payload = payload.ToArray();
                item.CapturedRevision = item.SourceRevision;
                item.NeedsCapture = false;
                item.NeedsPublication = true;
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (telemetry != null)
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_stat_force_next_flush()", ct);
            telemetry.RecordFactCapture(fresh, batch.Count, Math.Max(0, await BackendWalBytesAsync(ct) - initialWal));
        }
        return batch.Count;
    }

    private Task<long> BackendWalBytesAsync(CancellationToken ct) => db.Database.SqlQueryRaw<long>(
        """
        SELECT coalesce((SELECT wal_bytes::bigint FROM pg_stat_get_backend_wal(pg_backend_pid())),0) AS "Value"
        """).SingleAsync(ct);

    private static Dictionary<string,List<ParticipantDecision>> Scopes(MatchDecisions? fact) =>
        fact?.Decisions.GroupBy(d => $"{d.ChampionId}/{d.Role}").ToDictionary(g => g.Key,
            g => g.OrderBy(x => x.Family).ThenBy(x => x.Stage).ThenBy(x => x.PrefixHash)
                .ThenBy(x => x.ActionKey, StringComparer.Ordinal).ThenBy(x => x.Opponent).ThenBy(x => x.Win)
                .ThenBy(x => x.GoldBucket).ThenBy(x => x.TimingSeconds).ToList()) ?? [];

    private static MatchDecisions? ReadPayload(BuildLabMatchFact item)
    {
        using var payload = new BrotliStream(new MemoryStream(item.Payload!), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<MatchDecisions?>(payload);
    }

    public async Task<int> PublishAsync(bool fresh, CancellationToken ct)
    {
        var batch = await db.Set<BuildLabMatchFact>().AsNoTracking()
            .Where(f => f.NeedsPublication && f.Fresh == fresh)
            .OrderBy(f => f.CapturedRevision).ThenBy(f => f.MatchId).Take(96).ToListAsync(ct);
        if (batch.Count == 0) return 0;
        var rows = new List<string>();
        foreach (var item in batch)
        {
            var fact = ReadPayload(item);
            var decisions = fact?.Decisions.ToLookup(d => d.ChampionId);
            foreach (var champion in item.Champions.Prepend(0))
            {
                rows.Add(JsonSerializer.Serialize(new
                {
                    item.MatchId, item.Patch, ChampionId = champion,
                    Revision = item.CapturedRevision!.Value.Ticks, Present = fact != null,
                    Region = fact?.Region ?? "", Decisions = decisions?[champion].ToArray() ?? []
                }));
            }
        }
        await store.ExecuteAsync("INSERT INTO research.match_decisions_v1 FORMAT JSONEachRow", ct, data: string.Join('\n', rows));
        foreach (var group in batch.GroupBy(f => f.Patch))
        {
            var ids = group.Select(f => f.MatchId).ToArray();
            var revisions = group.Select(f => f.CapturedRevision!.Value).ToArray();
            var receipts = await db.Database.SqlQuery<Receipt>($"""
                WITH acknowledged AS (
                    UPDATE "BuildLabMatchFacts" f SET "PublishedRevision"=r.rev, "NeedsPublication"=false,
                        "PublishedAtUtc"=CASE WHEN f."PublishedRevision" IS DISTINCT FROM r.rev THEN now() ELSE f."PublishedAtUtc" END,
                        "NeedsInvalidation"=cardinality(f."ChangedScopes")>0
                    FROM unnest({ids},{revisions}) AS r(id,rev)
                    WHERE f."Patch"={group.Key} AND f."MatchId"=r.id AND f."CapturedRevision"=r.rev AND f."NeedsPublication"
                    RETURNING old."PublishedRevision" IS NULL AS first, new."PublishedAtUtc" AS counted),
                progress AS (
                    INSERT INTO "BuildLabScanCursors" AS c ("Patch","Mode","LastBacklog","LastTimelineSuccessAtUtc")
                    SELECT {group.Key},'FactPublication',count(*) FILTER (WHERE first),max(counted)
                    FROM acknowledged HAVING count(*)>0
                    ON CONFLICT ("Patch","Mode") DO UPDATE SET "LastBacklog"=c."LastBacklog"+excluded."LastBacklog",
                        "LastTimelineSuccessAtUtc"=greatest(c."LastTimelineSuccessAtUtc",excluded."LastTimelineSuccessAtUtc"))
                SELECT count(*)::integer AS "Acknowledged",count(*) FILTER (WHERE first)::integer AS "First" FROM acknowledged
                """).ToListAsync(ct);
            telemetry?.RecordFactPublication(fresh, receipts[0].Acknowledged, receipts[0].First);
        }
        return batch.Count;
    }

    public async Task<int> InvalidateAsync(CancellationToken ct)
    {
        var records = await db.Set<BuildLabMatchFact>().AsNoTracking().Where(f => f.NeedsInvalidation && !f.NeedsPublication)
            .OrderBy(f => f.PublishedAtUtc).Take(64)
            .Select(f => new { f.Patch, f.MatchId, f.PublishedRevision, f.ChangedScopes }).ToListAsync(ct);
        if (records.Count == 0) return 0;
        foreach (var group in records.GroupBy(f => f.Patch))
        {
            var scopes = group.SelectMany(f => f.ChangedScopes).Distinct().Select(key => key.Split('/')).ToArray();
            var champions = scopes.Select(parts => int.Parse(parts[0])).ToArray();
            var roles = scopes.Select(parts => parts[1]).ToArray();
            if (cache != null)
                await cache.RemoveByTagAsync(scopes.Select(parts => $"build-lab:{group.Key}:{parts[0]}:{parts[1]}")
                    .Append($"item-purchases:{group.Key}"), ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "ChampionBuildRefreshScope" s SET "AttemptId"={Guid.Empty},"AttemptedAtUtc"={DateTime.UnixEpoch},
                    "CompletedAtUtc"=NULL FROM unnest({champions},{roles}) AS affected(champion,role)
                WHERE s."Patch"={group.Key} AND s."ChampionId"=affected.champion AND s."Role"=affected.role
                """, ct);
            var ids = group.Select(f => f.MatchId).ToArray();
            var revisions = group.Select(f => f.PublishedRevision!.Value).ToArray();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE "BuildLabMatchFacts" f SET "NeedsInvalidation"=false, "ChangedScopes"=ARRAY[]::text[]
                FROM unnest({ids},{revisions}) AS r(id,rev) WHERE f."Patch"={group.Key} AND f."MatchId"=r.id
                AND f."PublishedRevision"=r.rev AND f."CapturedRevision"=r.rev AND NOT f."NeedsPublication"
                """, ct);
            await tx.CommitAsync(ct);
        }
        return records.Count;
    }

    public async Task<bool> PromoteAsync(string patch, CancellationToken ct)
    {
        if (await db.Set<BuildLabScanCursor>().AnyAsync(c => c.Patch == patch && c.Mode == "FactServing", ct) ||
            !await db.Set<BuildLabScanCursor>().AnyAsync(c => c.Patch == patch && c.Mode == "FactBaseline" && c.LastCompletedSweepAtUtc != null, ct))
            return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var owns = await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(hashtextextended('transcendence:build-lab-refresh',0)) AS "Value"
            """).SingleAsync(ct);
        if (!owns || await db.BuildLabProcessedMatches.Where(b => b.Patch == patch).AnyAsync(b =>
                !db.Set<BuildLabMatchFact>().Any(f => f.MatchId == b.MatchId && f.Patch == patch && f.PublishedRevision != null), ct))
            return false;
        var legacyCount = await db.BuildLabProcessedMatches.Where(b => b.Patch == patch).LongCountAsync(ct);
        var coverage = await db.BuildLabCoverage.Where(c => c.Patch == patch && c.Region == "ALL").Select(c => c.Matches).SingleOrDefaultAsync(ct);
        if (legacyCount != coverage || !await VerifySampleAsync(patch, ct)) return false;
        var expectedCount = await db.Set<BuildLabMatchFact>().Where(f => f.Patch == patch && f.PublishedRevision != null).LongCountAsync(ct);
        var inventory = await store.ExecuteAsync("""
            SELECT count() FROM research.match_decisions_v1 FINAL WHERE Patch={patch:String} AND ChampionId=0 FORMAT TSV
            """, ct, new Dictionary<string,string> { ["patch"] = patch });
        if (long.Parse(inventory.Trim()) < expectedCount) return false;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BuildLabScanCursors" ("Patch","Mode","LastCompletedSweepAtUtc","LastBacklog") VALUES ({patch},'FactServing',now(),{expectedCount})
            ON CONFLICT DO NOTHING
            """, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> VerifySampleAsync(string patch, CancellationToken ct)
    {
        var sample = await db.Set<BuildLabMatchFact>().AsNoTracking().Where(f => f.Patch == patch &&
                f.PublishedRevision == f.CapturedRevision && f.PublishedRevision != null && !f.NeedsCapture && !f.NeedsPublication)
            .OrderBy(f => f.MatchId).Take(12).ToListAsync(ct);
        if (sample.Count == 0) return false;
        var published = await store.ExecuteAsync("""
            SELECT MatchId, ChampionId, Revision, Region, Present, Decisions FROM research.match_decisions_v1 FINAL
            WHERE Patch={patch:String} AND MatchId IN {ids:Array(UUID)} FORMAT JSONEachRow
            """, ct, new Dictionary<string,string> { ["patch"] = patch,
                ["ids"] = "[" + string.Join(',', sample.Select(f => "'" + f.MatchId + "'")) + "]" });
        var actual = ResearchClickHouse.ReadRows<PublishedDecisions>(published).ToDictionary(x => (x.MatchId, x.ChampionId));
        foreach (var item in sample)
        {
            var expected = ReadPayload(item);
            foreach (var champion in item.Champions.Prepend(0))
                if (!actual.TryGetValue((item.MatchId, champion), out var row) || row.Revision != item.PublishedRevision!.Value.Ticks ||
                    row.Present != (expected != null) || row.Region != (expected?.Region ?? "") ||
                    !row.Decisions.SequenceEqual(expected?.Decisions.Where(d => d.ChampionId == champion) ?? []))
                    return false;
        }
        return true;
    }

    private sealed record PublishedDecisions(Guid MatchId, int ChampionId, long Revision, string Region, bool Present, ParticipantDecision[] Decisions);

    public async Task<int> ReconcilePublicationAsync(CancellationToken ct)
    {
        var patch = await db.Set<BuildLabScanCursor>().Where(c => c.Mode == ReconcileMode)
            .OrderBy(c => db.Set<BuildLabScanCursor>().Where(r => r.Mode == "FactInventory" && r.Patch == c.Patch)
                .Select(r => r.LastTimelineSuccessAtUtc).FirstOrDefault() ?? DateTime.UnixEpoch)
            .Select(c => c.Patch).FirstOrDefaultAsync(ct);
        if (patch == null) return 0;
        var cursor = await db.Set<BuildLabScanCursor>().FindAsync([patch, "FactInventory"], ct);
        if (cursor == null)
        {
            cursor = new BuildLabScanCursor { Patch = patch, Mode = "FactInventory" };
            db.Add(cursor);
        }
        var serving = await db.Set<BuildLabScanCursor>().FindAsync([patch, "FactServing"], ct);
        if (serving != null && cursor.LastCompletedSweepAtUtc > DateTime.UtcNow.AddHours(-6))
        {
            var observed = await store.ExecuteAsync("""
                SELECT count() FROM research.match_decisions_v1 FINAL WHERE Patch={patch:String} AND ChampionId=0 FORMAT TSV
                """, ct, new Dictionary<string,string> { ["patch"] = patch });
            var committed = await db.Set<BuildLabScanCursor>().Where(c => c.Patch == patch && c.Mode == "FactPublication")
                .Select(c => c.LastBacklog).SingleOrDefaultAsync(ct);
            if (long.Parse(observed.Trim()) < (committed ?? serving.LastBacklog ?? 1))
                cursor.LastCompletedSweepAtUtc = null;
        }
        cursor.LastTimelineSuccessAtUtc = DateTime.UtcNow;
        if (cursor.LastCompletedSweepAtUtc > DateTime.UtcNow.AddHours(-6))
        {
            await db.SaveChangesAsync(ct);
            return 0;
        }
        var after = cursor.LastMatchId ?? Guid.Empty;
        var page = await db.Set<BuildLabMatchFact>().Where(f => f.Patch == patch && f.MatchId.CompareTo(after) > 0 &&
                f.PublishedRevision != null && !f.NeedsPublication)
            .OrderBy(f => f.MatchId).Take(256).Select(f => new { f.MatchId, f.PublishedRevision }).ToListAsync(ct);
        if (page.Count > 0)
        {
            var ids = string.Join(',', page.Select(f => "'" + f.MatchId + "'"));
            var body = await store.ExecuteAsync("""
                SELECT MatchId, Revision FROM research.match_decisions_v1 FINAL
                WHERE Patch={patch:String} AND ChampionId=0 AND MatchId IN {ids:Array(UUID)} FORMAT JSONEachRow
                """, ct, new Dictionary<string,string> { ["patch"] = patch, ["ids"] = "[" + ids + "]" });
            var observed = ResearchClickHouse.ReadRows<PublishedFact>(body).ToDictionary(f => f.MatchId);
            var missing = page.Where(f => !observed.TryGetValue(f.MatchId, out var row) ||
                row.Revision < f.PublishedRevision!.Value.Ticks).Select(f => f.MatchId).ToList();
            if (missing.Count > 0)
                await db.Set<BuildLabMatchFact>().Where(f => f.Patch == patch && missing.Contains(f.MatchId))
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.NeedsPublication, true), ct);
        }
        cursor.LastMatchId = page.Count == 256 ? page[^1].MatchId : null;
        cursor.LastCompletedSweepAtUtc = page.Count == 256 ? null : DateTime.UtcNow;
        if (serving != null && page.Count < 256)
            serving.LastBacklog = await db.Set<BuildLabMatchFact>().Where(f => f.Patch == patch && f.PublishedRevision != null)
                .LongCountAsync(ct);
        await db.SaveChangesAsync(ct);
        return page.Count;
    }

    private sealed record Receipt(int Acknowledged, int First);
    private sealed record PublishedFact(Guid MatchId, long Revision);
    private sealed record Source(Guid Id, long MatchDate, DateTime? Revision);
}
