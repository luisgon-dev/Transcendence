using System.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Analytics;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed class ChampionBuildCheckpoint(TranscendenceContext db, ChampionBuildRefreshScope scope, Guid claim,
    IStorageMaintenanceSliceGate? gate, IAnalyticsPressureGate? pressure, AnalyticsProjectionMode mode, ChampionBuildReadBudget? readBudget,
    PrecomputedAnalyticsTelemetry? telemetry, bool retainPublishedInputs = false)
{
    private const int PageSize = ChampionBuildInputSource.PageSize;
    private readonly ChampionBuildInputSource source = new(db, scope.Patch, scope.ChampionId, scope.Role);
    private sealed record Page(int Bucket, int Number, byte[] Members, string? Revision);

    internal async Task<int> AdvanceAsync(int pageLimit, TimeSpan captureBudget,
        Func<List<ChampionBuildInput>, CancellationToken, Task<int>> publish, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var existing = db.Set<ChampionBuildWork>().AsNoTracking()
            .Where(w => w.Patch == scope.Patch && w.ChampionId == scope.ChampionId && w.Role == scope.Role);
        var work = await SliceAsync(async token => await existing.SingleOrDefaultAsync(token) ?? await CreateAsync(token), ct);
        if (work == null) return 0;
        // Upgrade older checkpoints under the same page budget as captures. A
        // timeout during the final repeatable-read proof won't undo this progress.
        var pending = await SliceAsync(token => db.Set<ChampionBuildWorkPage>().AsNoTracking()
            .Where(p => p.WorkId == work.Id && (p.Revision == null || p.Revision.StartsWith("v1.")))
            .OrderBy(p => p.Revision != null).ThenBy(p => p.Bucket).ThenBy(p => p.Number)
            .Select(p => new Page(p.Bucket, p.Number, p.Members, p.Revision))
            .Take(pageLimit + 1).ToListAsync(token), ct);
        // A one-page build can capture inside the publishing snapshot without rereading every input.
        if (pending.Count == 1 && pending[0].Revision == null && scope.EligibleGames <= PageSize)
            return await VerifyAndPublishAsync(work, pageLimit, publish, ct);
        foreach (var page in pending.Take(pageLimit))
        {
            if (!await SliceAsync(token => page.Revision == null
                    ? CaptureAsync(work.Id, page, token)
                    : UpgradeAsync(work.Id, page, token), ct)) return 0;
            // Leave time for a cold read. Resume from committed pages instead of cancelling midway through the next one.
            if (Stopwatch.GetElapsedTime(started) >= captureBudget) return 0;
        }
        if (pending.Count > pageLimit) return 0;
        return await VerifyAndPublishAsync(work, pageLimit - pending.Count, publish, ct);
    }

    private async Task<T> SliceAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken ct, bool finalizing = false)
    {
        if (pressure != null && !await pressure.CanContinueAsync(finalizing ? AnalyticsProjectionMode.Incremental : mode, ct))
            throw new StorageMaintenanceDeferredException("champion-build-page");
        var value = await StorageMaintenanceSlices.RunAsync(gate, "champion-build-page", run, ct);
        readBudget?.RecordPage();
        return value;
    }

    private Task<bool> OwnsScopeAsync(CancellationToken ct) => db.Database.SqlQuery<bool>($"""
        SELECT TRUE AS "Value" FROM "ChampionBuildRefreshScope" WHERE "Patch"={scope.Patch} AND "ChampionId"={scope.ChampionId}
            AND "Role"={scope.Role} AND "AttemptId"={claim} FOR UPDATE
        """).SingleOrDefaultAsync(ct);

    private async Task<ChampionBuildWork?> CreateAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await OwnsScopeAsync(ct)) return null;
        var members = await source.MembersAsync(ct);
        var work = new ChampionBuildWork
        {
            Id = Guid.NewGuid(),
            Patch = scope.Patch,
            ChampionId = scope.ChampionId,
            Role = scope.Role,
            Buckets = 1
        };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ChampionBuildWork" ("Id","Patch","ChampionId","Role","Buckets") VALUES
            ({work.Id},{work.Patch},{work.ChampionId},{work.Role},{work.Buckets})
            """, ct);
        // Keep adjacent UUIDv7 participants together. Existing checkpoints retain their original buckets.
        foreach (var page in ReconcileMembers(members, [], 0).Values)
            await ResetPageAsync(work.Id, page, ct);
        await transaction.CommitAsync(ct);
        return work;
    }

    private static Guid[] Unpack(byte[] members)
    {
        var ids = new Guid[members.Length / 16];
        for (var i = 0; i < ids.Length; i++) ids[i] = new Guid(members.AsSpan(i * 16, 16));
        return ids;
    }

    private static Dictionary<(int, int), Page> ReconcileMembers(List<Guid> members, Dictionary<(int, int), Page> pages, int appendBucket)
    {
        var remaining = members.ToHashSet();
        var current = new Dictionary<(int, int), Page>();
        foreach (var page in pages.Values)
        {
            var kept = Unpack(page.Members).Where(remaining.Remove).ToArray();
            if (kept.Length > 0)
                current[(page.Bucket, page.Number)] = kept.Length * 16 == page.Members.Length
                    ? page : page with { Members = kept.SelectMany(id => id.ToByteArray()).ToArray() };
        }
        var next = pages.Values.Where(p => p.Bucket == appendBucket).Select(p => p.Number).DefaultIfEmpty(-1).Max() + 1;
        foreach (var additions in remaining.Order().Chunk(PageSize))
        {
            current[(appendBucket, next)] = new Page(appendBucket, next, additions.SelectMany(id => id.ToByteArray()).ToArray(), null);
            next++;
        }
        return current;
    }

    private Task<int> ResetPageAsync(Guid workId, Page page, CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
        INSERT INTO "ChampionBuildWorkPage" ("WorkId","Bucket","Number","Members") VALUES ({workId},{page.Bucket},{page.Number},{page.Members})
        ON CONFLICT ("WorkId","Bucket","Number") DO UPDATE SET "Members"=excluded."Members","Revision"=NULL,"Inputs"=NULL
        """, ct);

    private async Task<bool> UpgradeAsync(Guid workId, Page page, CancellationToken ct)
    {
        var revision = await source.UpgradeAsync(Unpack(page.Members), page.Revision!, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await OwnsScopeAsync(ct)) return false;
        var current = db.Set<ChampionBuildWorkPage>().Where(p => p.WorkId == workId &&
            p.Bucket == page.Bucket && p.Number == page.Number && p.Revision == page.Revision);
        var updated = revision == null
            ? await current.ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, (string?)null)
                .SetProperty(p => p.Inputs, (byte[]?)null), ct)
            : await current.ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, revision), ct);
        await transaction.CommitAsync(ct);
        if (updated == 1) telemetry?.RecordBuildCheckpointPage("verify");
        return updated == 1;
    }

    private async Task<bool> CaptureAsync(Guid workId, Page page, CancellationToken ct)
    {
        var (revision, inputs) = await source.CaptureAsync(Unpack(page.Members), ct);
        var bytes = await EncodeInputsAsync(inputs, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await OwnsScopeAsync(ct)) return false;
        var updated = await db.Set<ChampionBuildWorkPage>().Where(p => p.WorkId == workId && p.Bucket == page.Bucket &&
                p.Number == page.Number && p.Revision == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Inputs, bytes).SetProperty(x => x.Revision, revision), ct);
        await transaction.CommitAsync(ct);
        if (updated == 1) telemetry?.RecordBuildCheckpointPage("capture");
        return updated == 1;
    }

    private static async Task<byte[]> EncodeInputsAsync(List<ChampionBuildInput> inputs, CancellationToken ct)
    {
        using var encoded = new MemoryStream();
        using (var compressor = new BrotliStream(encoded, CompressionLevel.Fastest, true))
            await JsonSerializer.SerializeAsync(compressor, inputs, cancellationToken: ct);
        return encoded.ToArray();
    }

    private async Task<int> VerifyAndPublishAsync(ChampionBuildWork work, int repairsAvailable, Func<List<ChampionBuildInput>, CancellationToken, Task<int>> publish,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var pages = await SliceAsync(token => db.Set<ChampionBuildWorkPage>().AsNoTracking().Where(p => p.WorkId == work.Id)
            .Select(p => new Page(p.Bucket, p.Number, p.Members, p.Revision)).ToDictionaryAsync(p => (p.Bucket, p.Number), token), ct, finalizing: true);
        var members = await SliceAsync(source.MembersAsync, ct, finalizing: true);
        var current = ReconcileMembers(members, pages, work.Buckets);
        var removed = pages.Keys.Except(current.Keys).ToList();
        var changed = current.Values.Where(p => p.Revision == null || !pages.TryGetValue((p.Bucket, p.Number), out var saved) ||
            !saved.Members.AsSpan().SequenceEqual(p.Members)).ToDictionary(p => (p.Bucket, p.Number));
        if (changed.Count <= repairsAvailable)
        {
            var stable = pages.Values.Where(p => current.ContainsKey((p.Bucket, p.Number)) && !changed.ContainsKey((p.Bucket, p.Number)))
                .OrderBy(p => p.Bucket).ThenBy(p => p.Number);
            foreach (var page in stable)
            {
                var ids = Unpack(page.Members);
                var currentInputs = await SliceAsync(token => source.VerifyAsync(ids, page.Revision!, token), ct, finalizing: true);
                telemetry?.RecordBuildCheckpointPage("verify");
                if (!currentInputs)
                    changed[(page.Bucket, page.Number)] = page;
                // A later attempt must verify every page again in its own repeatable-read snapshot.
                if (changed.Count > repairsAvailable) break;
            }
        }

        if (changed.Count > repairsAvailable)
        {
            await SliceAsync(async token =>
            {
                if (!await OwnsScopeAsync(token)) return 0;
                foreach (var (bucket, number) in removed)
                    await db.Set<ChampionBuildWorkPage>().Where(p => p.WorkId == work.Id && p.Bucket == bucket && p.Number == number).ExecuteDeleteAsync(token);
                foreach (var page in changed.Values) await ResetPageAsync(work.Id, page, token);
                await transaction.CommitAsync(token);
                return 0;
            }, ct, finalizing: true);
            return 0;
        }

        var inputs = new List<ChampionBuildInput>(members.Count);
        var revised = new List<(Page Page, string Revision, byte[] Inputs)>();
        foreach (var page in changed.Values)
        {
            var capture = await SliceAsync(token => source.CaptureAsync(Unpack(page.Members), token), ct, finalizing: true);
            inputs.AddRange(capture.Inputs);
            if (retainPublishedInputs)
                revised.Add((page, capture.Revision, await EncodeInputsAsync(capture.Inputs, ct)));
            telemetry?.RecordBuildCheckpointPage("capture");
        }
        var orderedPages = pages.Values.Where(p => current.ContainsKey((p.Bucket, p.Number)) && !changed.ContainsKey((p.Bucket, p.Number)))
            .OrderBy(p => p.Bucket).ThenBy(p => p.Number);
        foreach (var batch in orderedPages.Chunk(8))
        {
            var first = batch[0];
            var last = batch[^1];
            var blobs = await SliceAsync(token => db.Set<ChampionBuildWorkPage>().AsNoTracking().Where(p => p.WorkId == work.Id &&
                (p.Bucket > first.Bucket || p.Bucket == first.Bucket && p.Number >= first.Number) &&
                (p.Bucket < last.Bucket || p.Bucket == last.Bucket && p.Number <= last.Number))
                .Select(p => new { p.Bucket, p.Number, p.Inputs }).ToListAsync(token), ct, finalizing: true);
            foreach (var blob in blobs)
            {
                var key = (blob.Bucket, blob.Number);
                if (!current.ContainsKey(key) || changed.ContainsKey(key)) continue;
                using var compressed = new BrotliStream(new MemoryStream(blob.Inputs!), CompressionMode.Decompress);
                inputs.AddRange((await JsonSerializer.DeserializeAsync<List<ChampionBuildInput>>(compressed, cancellationToken: ct))!);
                telemetry?.RecordBuildCheckpointPage("restore");
            }
        }
        return await SliceAsync(async token =>
        {
            if (!await OwnsScopeAsync(token)) return 0;
            var count = await publish(inputs, token);
            if (retainPublishedInputs && count > 0)
            {
                foreach (var (bucket, number) in removed)
                    await db.Set<ChampionBuildWorkPage>().Where(p => p.WorkId == work.Id && p.Bucket == bucket && p.Number == number).ExecuteDeleteAsync(token);
                foreach (var (page, revision, bytes) in revised)
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO "ChampionBuildWorkPage" ("WorkId","Bucket","Number","Members","Revision","Inputs")
                        VALUES ({work.Id},{page.Bucket},{page.Number},{page.Members},{revision},{bytes})
                        ON CONFLICT ("WorkId","Bucket","Number") DO UPDATE SET "Members"=excluded."Members",
                            "Revision"=excluded."Revision","Inputs"=excluded."Inputs"
                        """, token);
            }
            else
                await db.Set<ChampionBuildWork>().Where(w => w.Id == work.Id).ExecuteDeleteAsync(token);
            await transaction.CommitAsync(token);
            return count;
        }, ct, finalizing: true);
    }
}
