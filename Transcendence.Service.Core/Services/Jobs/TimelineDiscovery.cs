using Microsoft.EntityFrameworkCore;
using Npgsql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.Service.Core.Services.Jobs.Configuration;

namespace Transcendence.Service.Core.Services.Jobs;

internal sealed class TimelineDiscovery(TranscendenceContext db, TimelineIngestionOptions options, int schema)
{
    private const string Source = """
        SELECT "Id", "MatchId", "MatchDate", "FetchedAt", "Status", "Duration", "Patch", "QueueId", "QueueType" FROM "Matches"
        """;
    private const string FreshPage = Source + """
         WHERE "Status" = 1 AND "FetchedAt" IS NOT NULL
          AND ("FetchedAt", "Id") > (@fetched, @id)
        ORDER BY "FetchedAt", "Id" LIMIT @size
        """;
    private const string HistoryPage = Source + """
         WHERE ("MatchDate", "Id") < (@date, @id)
        ORDER BY "MatchDate" DESC, "Id" DESC LIMIT @size
        """;
    private const string Eligibility = """
        SELECT m."Id", m."MatchId", m."MatchDate", m."FetchedAt", s."LastAttemptAtUtc",
            m."Status" = 1 AND m."MatchId" IS NOT NULL AND m."MatchId" <> '' AND m."Duration" > 0
            AND (m."QueueId" = 420 OR (m."QueueId" = 0 AND m."QueueType" = '420'))
            AND (@patch = '' OR m."Patch" IS NOT DISTINCT FROM @patch)
            AND s."Status" IS DISTINCT FROM 3
            AND NOT EXISTS (SELECT 1 FROM "MatchArchiveEntries" a WHERE a."MatchId" = m."Id")
            AND (NOT EXISTS (SELECT 1 FROM "MatchParticipantTimelineSnapshots" t
                             WHERE t."MatchId" = m."Id" AND t."MinuteMark" = @minute)
                OR (s."Status" = 1 AND s."SchemaVersion" < @schema)
                OR (@coaching AND NOT EXISTS (SELECT 1 FROM "CoachingTimelinePayloads" c
                    WHERE c."MatchId" = m."Id" AND c."CaptureVersion" >= @capture))) IS TRUE AS "Eligible"
        FROM page m LEFT JOIN "MatchTimelineFetchStates" s ON s."MatchId" = m."Id"
        """;
    internal const string FreshDiscoverySql = "WITH page AS MATERIALIZED (" + FreshPage + ") " + Eligibility;
    internal const string HistoryDiscoverySql = "WITH page AS MATERIALIZED (" + HistoryPage + ") " + Eligibility;
    private const string WorkEligibilitySql = "WITH page AS MATERIALIZED (" + Source + " WHERE \"Id\" = ANY(@ids)) " + Eligibility;
    private static readonly Guid LastGuid = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private TimeSpan Cooldown => TimeSpan.FromMinutes(Math.Max(0, options.BackfillReattemptCooldownMinutes));
    private DateTime LeaseUntil(DateTime now) => now + TimeSpan.FromMinutes(Math.Max(5, options.BackfillReattemptCooldownMinutes));

    internal async Task<Batch> PrepareAsync(int budget, int pagesPerLane, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var patch = await PatchAsync(ct);
        var scope = $"{patch}:{schema}:{Math.Max(1, options.MinuteMark)}:{(options.CaptureCoachingTimeline ? CoachingTimelineCodec.RichCaptureVersion : 0)}";
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(693071134, 1) AS \"Value\"").SingleAsync(ct))
            return new Batch([], 0, 0);
        var positions = await db.Set<TimelineDiscoveryCursor>().ToDictionaryAsync(x => x.Fresh, ct);
        var fresh = Position(true);
        var history = Position(false);
        var scannedFresh = await DiscoverAsync(fresh, patch, now, budget, pagesPerLane, ct);
        var scannedHistory = await DiscoverAsync(history, patch, now, budget, pagesPerLane, ct);
        var freshWork = await DueAsync(true, patch, budget, now, ct);
        var historyWork = await DueAsync(false, patch, budget, now, ct);
        var first = (fresh.LastDispatchAtUtc ?? DateTime.MinValue) <= (history.LastDispatchAtUtc ?? DateTime.MinValue);
        var claims = new List<Dispatch>();
        while (claims.Count < budget && (freshWork.Count != 0 || historyWork.Count != 0))
        {
            var useFresh = historyWork.Count == 0 || freshWork.Count != 0 && first;
            var (work, riotMatchId) = (useFresh ? freshWork : historyWork).Dequeue();
            var token = Guid.NewGuid();
            work.Token = token;
            work.DueAtUtc = LeaseUntil(now);
            (useFresh ? fresh : history).LastDispatchAtUtc = now;
            claims.Add(new Dispatch(riotMatchId, new Claim(work.MatchId, token)));
            first = !useFresh;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new Batch(claims, scannedFresh, scannedHistory);

        TimelineDiscoveryCursor Position(bool isFresh)
        {
            if (!positions.TryGetValue(isFresh, out var position))
                db.Add(position = new TimelineDiscoveryCursor { Fresh = isFresh });
            if (position.Scope != scope)
            {
                position.Scope = scope;
                position.LastId = isFresh ? Guid.Empty : LastGuid;
                position.LastMatchDate = long.MaxValue;
                position.LastFetchedAtUtc = now.AddHours(-1);
                position.LastDispatchAtUtc = null;
            }
            return position;
        }
    }

    private async Task<int> DiscoverAsync(TimelineDiscoveryCursor cursor, string patch, DateTime now, int budget, int pagesPerLane, CancellationToken ct)
    {
        var size = Math.Clamp(options.BackfillBatchSize, 1, 1500);
        var capacity = Math.Max(size, budget * 2);
        var pending = await db.Set<TimelineDiscoveryWork>().Where(x => x.Fresh == cursor.Fresh && x.DueAtUtc <= now)
            .Take(capacity).CountAsync(ct);
        var scanned = 0;
        for (var page = 0; pending < capacity && page < pagesPerLane; page++)
        {
            var allowance = Math.Min(size, capacity - pending);
            var rows = cursor.Fresh
                ? await InspectAsync(FreshDiscoverySql, patch, [new("fetched", cursor.LastFetchedAtUtc), new("id", cursor.LastId), new("size", allowance)], ct)
                : await InspectAsync(HistoryDiscoverySql, patch, [new("date", cursor.LastMatchDate), new("id", cursor.LastId), new("size", allowance)], ct);
            scanned += rows.Count;
            if (rows.Count > 0)
            {
                var last = cursor.Fresh
                    ? rows.MaxBy(row => (row.FetchedAt, row.Id))!
                    : rows.MinBy(row => (row.MatchDate, row.Id))!;
                cursor.LastId = last.Id;
                if (cursor.Fresh) cursor.LastFetchedAtUtc = last.FetchedAt!.Value;
                else cursor.LastMatchDate = last.MatchDate;
                var eligible = rows.Where(row => row.Eligible).ToArray();
                if (eligible.Length > 0)
                {
                    var ids = eligible.Select(row => row.Id).ToArray();
                    var due = eligible.Select(row => NextAttempt(row.LastAttemptAtUtc, now)).ToArray();
                    pending += await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO "TimelineDiscoveryWork" ("MatchId", "Fresh", "DueAtUtc")
                        SELECT id, {cursor.Fresh}, due FROM unnest({ids}, {due}) w(id, due)
                        ON CONFLICT ("MatchId") DO NOTHING
                        """, ct);
                }
            }
            if (rows.Count < allowance)
            {
                cursor.LastId = cursor.Fresh ? Guid.Empty : LastGuid;
                cursor.LastMatchDate = long.MaxValue;
                if (cursor.Fresh) cursor.LastFetchedAtUtc = now.AddMinutes(-2);
                break;
            }
        }
        return scanned;
    }

    private async Task<Queue<(TimelineDiscoveryWork Work, string RiotMatchId)>> DueAsync(bool fresh, string patch, int budget, DateTime now, CancellationToken ct)
    {
        var rows = await db.Set<TimelineDiscoveryWork>().FromSql($"""
            SELECT * FROM "TimelineDiscoveryWork" WHERE "Fresh" = {fresh} AND "DueAtUtc" <= {now}
            ORDER BY "DueAtUtc", "MatchId" LIMIT {budget} FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        var ready = new Queue<(TimelineDiscoveryWork, string)>();
        if (rows.Count == 0) return ready;
        var states = (await InspectIdsAsync(rows.Select(r => r.MatchId).ToArray(), patch, ct)).ToDictionary(x => x.Id);
        foreach (var work in rows)
        {
            if (!states.TryGetValue(work.MatchId, out var state) || !state.Eligible)
                db.Remove(work);
            else if (NextAttempt(state.LastAttemptAtUtc, now) > now)
                work.DueAtUtc = NextAttempt(state.LastAttemptAtUtc, now);
            else
                ready.Enqueue((work, state.MatchId));
        }
        return ready;
    }

    internal async Task<Delivery?> BeginAsync(Guid match, Guid token, CancellationToken ct)
    {
        var executing = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var changed = await db.Set<TimelineDiscoveryWork>().Where(w => w.MatchId == match && w.Token == token)
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.Token, executing).SetProperty(w => w.DueAtUtc, LeaseUntil(now)), ct);
        if (changed == 0) return null;
        var state = (await InspectIdsAsync([match], await PatchAsync(ct), ct)).SingleOrDefault();
        if (state is { Eligible: true } && NextAttempt(state.LastAttemptAtUtc, now) <= now)
            return new Delivery(state.MatchId, executing);
        await SettleAsync(match, executing, state, now, ct);
        return null;
    }

    internal async Task FinishAsync(Guid match, Guid token, TimeSpan? retry, CancellationToken ct)
    {
        var state = (await InspectIdsAsync([match], await PatchAsync(ct), ct)).SingleOrDefault();
        var now = DateTime.UtcNow;
        var next = now + (retry > Cooldown ? retry.Value : Cooldown);
        await SettleAsync(match, token, state, next, ct);
    }

    private async Task SettleAsync(Guid match, Guid token, Candidate? state, DateTime earliest, CancellationToken ct)
    {
        var claim = db.Set<TimelineDiscoveryWork>().Where(w => w.MatchId == match && w.Token == token);
        if (state is not { Eligible: true })
            await claim.ExecuteDeleteAsync(ct);
        else
            await claim.ExecuteUpdateAsync(set => set.SetProperty(w => w.Token, (Guid?)null)
                .SetProperty(w => w.DueAtUtc, NextAttempt(state.LastAttemptAtUtc, earliest)), ct);
    }

    internal Task ReleaseAsync(IEnumerable<Guid> tokens, CancellationToken ct) =>
        db.Set<TimelineDiscoveryWork>().Where(w => w.Token.HasValue && tokens.Contains(w.Token.Value))
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.Token, (Guid?)null).SetProperty(w => w.DueAtUtc, DateTime.UtcNow), ct);

    private DateTime NextAttempt(DateTime? last, DateTime earliest) =>
        last is { } at && at + Cooldown > earliest ? at + Cooldown : earliest;

    private async Task<string> PatchAsync(CancellationToken ct) => options.BackfillCurrentPatchOnly
        ? await db.Patches.AsNoTracking().Where(p => p.IsActive).Select(p => p.Version).FirstOrDefaultAsync(ct) ?? ""
        : "";

    private Task<List<Candidate>> InspectIdsAsync(Guid[] ids, string patch, CancellationToken ct) =>
        InspectAsync(WorkEligibilitySql, patch, [new("ids", ids)], ct);

    private Task<List<Candidate>> InspectAsync(string query, string patch, NpgsqlParameter[] parameters, CancellationToken ct) =>
        db.Database.SqlQueryRaw<Candidate>(query,
            [.. parameters, new NpgsqlParameter("patch", patch), new NpgsqlParameter("minute", Math.Max(1, options.MinuteMark)),
                new NpgsqlParameter("schema", schema), new NpgsqlParameter("coaching", options.CaptureCoachingTimeline),
                new NpgsqlParameter("capture", CoachingTimelineCodec.RichCaptureVersion)]).ToListAsync(ct);

    private sealed record Candidate(Guid Id, string MatchId, long MatchDate, DateTime? FetchedAt, DateTime? LastAttemptAtUtc, bool Eligible);
    internal sealed record Batch(List<Dispatch> Jobs, int FreshScanned, int HistoryScanned);
    internal sealed record Claim(Guid MatchId, Guid Token);
    internal sealed record Dispatch(string RiotMatchId, Claim Claim);
    internal sealed record Delivery(string MatchId, Guid Token);
}
