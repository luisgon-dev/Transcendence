using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Regex = System.Text.RegularExpressions.Regex;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Testcontainers.PostgreSql;
using Transcendence.Data;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.IntegrationTests.Support;
using Xunit.Abstractions;

namespace Transcendence.IntegrationTests;

[Collection(PostgresIntegrationCollection.Name)]
public sealed class LoadoutRevisionPostgresTests(PostgresIntegrationFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() { fixture.RestoreHangfireLogger(); return Task.CompletedTask; }

    [Fact]
    public async Task OldWriterCorrection_RollbackAndReadoption_RefreshBothL1AndSerializedL2()
    {
        var row = (await SeedAsync(1, legacyRunes: true))[0];
        await using (var db = Db())
            await db.Database.ExecuteSqlAsync($"UPDATE \"MatchParticipants\" SET \"LoadoutRevision\"=NULL WHERE \"Id\"={row.Id}");
        using var cacheServices = new ServiceCollection().AddDistributedMemoryCache().BuildServiceProvider();
        IDistributedCache wire = new WireCache(cacheServices.GetRequiredService<IDistributedCache>());
        using var first = Reader(wire);
        using var a = first.CreateClient();
        var initial = await ReadAsync(a, row.SummonerId, 1);
        initial["runesDetail"]!["primarySelections"]!.AsArray().Should().BeEmpty();
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(old);
            await old.MatchParticipantRunes.Where(r => r.MatchParticipantId == row.Id).ExecuteDeleteAsync();
            old.MatchParticipantRunes.AddRange(StructuredRunes(row.Id));
            await old.SaveChangesAsync();
            (await ParentUpdates(old) - updatesBefore).Should().Be(1, "old repair delete/reinsert must advance once, not per rune");
            await tx.CommitAsync();
        }
        var afterRepair = await ReadAsync(a, row.SummonerId, 2);
        afterRepair["runesDetail"]!["primarySelections"]!.AsArray().Count.Should().Be(4);
        var repairedRevision = await Revision(row.Id);
        repairedRevision.Should().NotBeNull();
        await using (var old = Old())
        {
            var item = await old.MatchParticipantItems.SingleAsync(i => i.MatchParticipantId == row.Id && i.SlotIndex == 0);
            item.ItemId = 777;
            await old.SaveChangesAsync();
        }
        var corrected = await ReadAsync(a, row.SummonerId, 3);
        corrected["items"]![0]!.GetValue<int>().Should().Be(777);
        (await Revision(row.Id) != repairedRevision).Should().BeTrue();

        // Roll back to the pre-revision writer while cached new-reader data remains in shared L2.
        await using (var old = Old())
        {
            await old.MatchParticipantRunes.Where(r => r.MatchParticipantId == row.Id && r.SelectionTree == RuneSelectionTree.Primary)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.StyleId, 8100));
        }
        using var readopted = Reader(wire);
        using var b = readopted.CreateClient();
        var readoption = await ReadAsync(b, row.SummonerId, 4);
        readoption["runesDetail"]!["primaryStyleId"]!.GetValue<int>().Should().Be(8100);
        // An old bulk delete must invalidate populated entries, and a later COPY/backfill must
        // invalidate the resulting empty entry without any application-side revision write.
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(old);
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == row.Id).ExecuteDeleteAsync();
            await old.MatchParticipantRunes.Where(i => i.MatchParticipantId == row.Id).ExecuteDeleteAsync();
            (await ParentUpdates(old) - updatesBefore).Should().Be(1);
            await tx.CommitAsync();
        }
        var empty = await ReadAsync(b, row.SummonerId, 5);
        empty["items"]!.AsArray().Select(i => i!.GetValue<int>()).Should().OnlyContain(i => i == 0);
        empty["runesDetail"]!["primarySelections"]!.AsArray().Should().BeEmpty();
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var copy = await connection.BeginBinaryImportAsync("COPY \"MatchParticipantItems\" (\"MatchParticipantId\",\"SlotIndex\",\"ItemId\",\"PatchVersion\") FROM STDIN (FORMAT BINARY)");
            await copy.StartRowAsync();
            await copy.WriteAsync(row.Id); await copy.WriteAsync(0); await copy.WriteAsync(888); await copy.WriteAsync("88.1");
            await copy.CompleteAsync();
        }
        var backfilled = await ReadAsync(b, row.SummonerId, 6);
        backfilled["items"]![0]!.GetValue<int>().Should().Be(888);
        output.WriteLine("Mixed model old EF repair, bulk UPDATE/DELETE, rollback/readoption and COPY after cached empty all returned fresh HTTP data; shared L2 retained throughout.");
    }

    [Fact]
    public async Task TransactionCoalescing_CoversNoOps_Moves_UnrelatedParentUpdates_AndAbort()
    {
        var rows = await SeedAsync(2);
        var before = await Revision(rows[0].Id);
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(old);
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == rows[0].Id)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.ItemId, i => i.ItemId));
            (await ParentUpdates(old) - updatesBefore).Should().Be(0);
            await tx.CommitAsync();
        }
        (await Revision(rows[0].Id)).Should().Be(before);
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(old);
            await old.MatchParticipants.Where(p => p.Id == rows[0].Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.Kills, p => p.Kills + 1));
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == rows[0].Id).ExecuteUpdateAsync(set => set.SetProperty(i => i.ItemId, 999));
            await old.MatchParticipantRunes.Where(i => i.MatchParticipantId == rows[0].Id).ExecuteDeleteAsync();
            old.MatchParticipantRunes.AddRange(StructuredRunes(rows[0].Id));
            await old.SaveChangesAsync();
            (await ParentUpdates(old) - updatesBefore).Should().Be(2, "one unrelated update plus exactly one revision update");
            await tx.CommitAsync();
        }
        var committed = await Revision(rows[0].Id);
        (committed != before).Should().BeTrue();
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == rows[0].Id).ExecuteDeleteAsync();
            await tx.RollbackAsync();
        }
        (await Revision(rows[0].Id)).Should().Be(committed);
        await using (var old = Old())
        {
            await using var tx = await old.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(old);
            // Move one source row: both the old and new participant must get a fresh token.
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == rows[1].Id && i.SlotIndex == 0).ExecuteDeleteAsync();
            await old.MatchParticipantItems.Where(i => i.MatchParticipantId == rows[0].Id && i.SlotIndex == 0)
                .ExecuteUpdateAsync(set => set.SetProperty(i => i.MatchParticipantId, rows[1].Id));
            (await ParentUpdates(old) - updatesBefore).Should().Be(2);
            await tx.CommitAsync();
        }
        (await Revision(rows[0].Id) != committed).Should().BeTrue();
        await using var check = Db();
        var tokens = await check.MatchParticipants.Where(p => p.Id == rows[0].Id || p.Id == rows[1].Id).Select(p => p.LoadoutRevision).ToListAsync();
        tokens.Distinct().Should().ContainSingle("one transaction token is safe because participant ID is also in the key");
    }

    [Fact]
    public async Task ConcurrentOldWriters_SerializeTokens_WithoutBlockingCommittedHistoryReads()
    {
        var row = (await SeedAsync(1))[0];
        var before = await Revision(row.Id);
        await using var left = Old(); await using var right = Old();
        await using var a = await left.Database.BeginTransactionAsync();
        await using var b = await right.Database.BeginTransactionAsync();
        await left.MatchParticipantItems.Where(i => i.MatchParticipantId == row.Id && i.SlotIndex == 0).ExecuteUpdateAsync(set => set.SetProperty(i => i.ItemId, 111));
        var tokenA = await left.Database.SqlQuery<Guid>($"SELECT \"LoadoutRevision\" AS \"Value\" FROM \"MatchParticipants\" WHERE \"Id\"={row.Id}").SingleAsync();
        var second = right.MatchParticipantItems.Where(i => i.MatchParticipantId == row.Id && i.SlotIndex == 1).ExecuteUpdateAsync(set => set.SetProperty(i => i.ItemId, 222));
        await using (var read = Db())
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            (await read.MatchParticipants.Where(p => p.Id == row.Id).Select(p => p.LoadoutRevision).SingleAsync(deadline.Token)).Should().Be(before);
            (await read.MatchParticipantItems.Where(i => i.MatchParticipantId == row.Id && i.SlotIndex == 0).Select(i => i.ItemId).SingleAsync(deadline.Token)).Should().Be(100);
        }
        await a.CommitAsync();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        var tokenB = await right.Database.SqlQuery<Guid>($"SELECT \"LoadoutRevision\" AS \"Value\" FROM \"MatchParticipants\" WHERE \"Id\"={row.Id}").SingleAsync();
        tokenB.Should().NotBe(tokenA);
        await b.CommitAsync();
        (await Revision(row.Id)).Should().Be(tokenB);
        await using var final = Db();
        (await final.MatchParticipantItems.Where(i => i.MatchParticipantId == row.Id && i.SlotIndex < 2).OrderBy(i => i.SlotIndex).Select(i => i.ItemId).ToListAsync()).Should().Equal(111, 222);
    }

    [Fact]
    public async Task RepeatedInserts_DoNotSkipRevisionAfterSavepointRollbackOrNextTransaction()
    {
        var id = (await SeedAsync(1))[0].Id;
        await using var db = Db();
        await db.MatchParticipantItems.Where(i => i.MatchParticipantId == id).ExecuteDeleteAsync();
        var original = await Revision(id);
        await db.Database.OpenConnectionAsync();

        Task Insert(int slot) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MatchParticipantItems" ("MatchParticipantId", "SlotIndex", "ItemId", "PatchVersion")
            VALUES ({id}, {slot}, 101, '88.1')
            """);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await tx.CreateSavepointAsync("before_insert");
            await Insert(0);
            await tx.RollbackToSavepointAsync("before_insert");
            await Insert(0);
            await Insert(1);
            await tx.CommitAsync();
        }
        var first = await Revision(id);
        Assert.NotEqual(original, first);
        await Insert(2);
        Assert.NotEqual(first, await Revision(id));
    }

    [Fact]
    public async Task NewIngestion_AddsNoParentUpdates_AndRepairsTouchOncePerTransaction()
    {
        // Rotate which writer runs first to avoid attributing warmup or host load to one mode.
        string[] modes = ["baseline-old-model-no-triggers", "old-model-with-triggers", "new-model-with-triggers"];
        const int measured = 9;
        var samples = modes.ToDictionary(mode => mode, _ => new List<(double Milliseconds, long Wal)>());
        for (var iteration = 0; iteration <= measured; iteration++)
        {
            for (var i = 0; i < modes.Length; i++)
            {
                var mode = modes[(iteration + i) % modes.Length];
                var recorder = new WriteRecorder();
                await using var db = mode.StartsWith("new") ? Db(recorder) : Old(recorder);
                await using var tx = await db.Database.BeginTransactionAsync();
                if (mode.Contains("no-triggers"))
                    foreach (var sql in new[] { "ALTER TABLE \"MatchParticipants\" DISABLE TRIGGER USER", "ALTER TABLE \"MatchParticipantItems\" DISABLE TRIGGER USER", "ALTER TABLE \"MatchParticipantRunes\" DISABLE TRIGGER USER" })
                        await db.Database.ExecuteSqlRawAsync(sql);
                var rows = BuildParticipants(100);
                db.MatchParticipants.AddRange(rows);
                var updatesBefore = await ParentUpdates(db);
                var startLsn = await db.Database.SqlQueryRaw<string>("SELECT pg_current_wal_insert_lsn()::text AS \"Value\"").SingleAsync();
                recorder.Commands.Clear();
                var clock = Stopwatch.StartNew();
                await db.SaveChangesAsync(); clock.Stop();
                var parentDelta = await ParentUpdates(db) - updatesBefore;
                output.WriteLine($"{mode} iteration={iteration}: updates_before={updatesBefore}, update_delta={parentDelta}");
                parentDelta.Should().Be(0, "the insert trigger stamps parents before children, without redundant UPDATEs");
                var bytes = await db.Database.SqlQuery<long>($"SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(),CAST({startLsn} AS pg_lsn))::bigint AS \"Value\"").SingleAsync();
                if (iteration > 0) samples[mode].Add((clock.Elapsed.TotalMilliseconds, bytes));
                if (iteration == 1)
                {
                    var sql = string.Join("\n", recorder.Commands);
                    output.WriteLine($"{mode}: 100 participants, 700 items, 900 runes; parent_updates=0; client_insert_statements parent={Regex.Matches(sql, "INSERT INTO \\\"MatchParticipants\\\"").Count}, item={Regex.Matches(sql, "INSERT INTO \\\"MatchParticipantItems\\\"").Count}, rune={Regex.Matches(sql, "INSERT INTO \\\"MatchParticipantRunes\\\"").Count}");
                    if (!mode.StartsWith("new")) sql.Should().NotContain("RETURNING \"LoadoutRevision\"");
                }
                await tx.RollbackAsync();
            }
        }
        foreach (var (mode, timings) in samples)
        {
            var medianTime = timings.Select(t => t.Milliseconds).Order().ElementAt(measured / 2);
            var medianWal = timings.Select(t => t.Wal).Order().ElementAt(measured / 2);
            output.WriteLine($"{mode}: SaveChanges median_ms={medianTime:F2}; WAL median_bytes={medianWal}; {measured} measured batches after warmup; PostgreSQL buffers not flushed.");
        }
    }

    [Fact]
    public async Task GuardedTruncateAndParentCascade_PreserveRevisionSafetyWithoutScanningSurvivors()
    {
        var row = (await SeedAsync(1))[0];
        await using (var db = Db())
        {
            var action = () => db.Database.ExecuteSqlRawAsync("TRUNCATE \"MatchParticipantItems\"");
            var error = await action.Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be("0A000");
        }
        await using (var db = Db())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var updatesBefore = await ParentUpdates(db);
            await db.MatchParticipants.Where(p => p.Id == row.Id).ExecuteDeleteAsync();
            (await ParentUpdates(db) - updatesBefore).Should().Be(0, "cascade deletion must not update parents that are being removed");
            await tx.CommitAsync();
        }
    }

    [Fact]
    public async Task Migration_ExpandsLegacyRowsAtomically_BoundsLocks_AndOldModelWorksAfterward()
    {
        await using var container = new PostgreSqlBuilder("postgres:18-alpine").WithDatabase("loadout_migration").WithUsername("proof").WithPassword("proof").Build();
        await container.StartAsync();
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(container.GetConnectionString(), pg => pg.MigrationsAssembly("Transcendence.Service")).Options;
        await using (var db = new TranscendenceContext(options))
            await db.GetService<IMigrator>().MigrateAsync("20261228050308_CoverSummonerSearchCandidates");
        Guid id;
        await using (var old = new LegacyLoadoutWriterContext(options))
        {
            var row = BuildParticipants(1)[0]; id = row.Id;
            old.MatchParticipants.Add(row); await old.SaveChangesAsync();
        }
        await using (var blocker = new NpgsqlConnection(container.GetConnectionString()))
        {
            await blocker.OpenAsync(); await using var tx = await blocker.BeginTransactionAsync();
            await using var hold = new NpgsqlCommand("LOCK TABLE \"MatchParticipants\" IN ROW EXCLUSIVE MODE", blocker, tx);
            await hold.ExecuteNonQueryAsync();
            await using var migrate = new TranscendenceContext(options);
            var clock = Stopwatch.StartNew();
            var action = () => migrate.Database.MigrateAsync();
            var error = await action.Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be("55P03");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(12));
            await tx.RollbackAsync();
        }
        await using (var db = new TranscendenceContext(options))
        {
            await db.Database.MigrateAsync();
            (await db.MatchParticipants.Where(p => p.Id == id).Select(p => p.LoadoutRevision).SingleAsync()).Should().BeNull("migration must not rewrite existing rows");
            (await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_trigger WHERE tgname LIKE 'TR_%Loadout_%' AND NOT tgisinternal AND tgenabled='O'").SingleAsync()).Should().Be(9);
        }
        await using (var old = new LegacyLoadoutWriterContext(options))
        {
            var item = await old.MatchParticipantItems.FirstAsync(i => i.MatchParticipantId == id);
            item.ItemId = 9999; await old.SaveChangesAsync();
        }
        await using (var db = new TranscendenceContext(options))
            (await db.MatchParticipants.Where(p => p.Id == id).Select(p => p.LoadoutRevision).SingleAsync()).Should().NotBeNull();
    }

    private TranscendenceContext Db(DbCommandInterceptor? recorder = null) => new(Options(recorder));
    private LegacyLoadoutWriterContext Old(DbCommandInterceptor? recorder = null) => new(Options(recorder));
    private DbContextOptions<TranscendenceContext> Options(DbCommandInterceptor? recorder)
    {
        var options = new DbContextOptionsBuilder<TranscendenceContext>().UseNpgsql(fixture.ConnectionString);
        if (recorder != null) options.AddInterceptors(recorder);
        return options.Options;
    }
    private async Task<Guid?> Revision(Guid id) { await using var db = Db(); return await db.MatchParticipants.Where(p => p.Id == id).Select(p => p.LoadoutRevision).SingleAsync(); }
    // Snapshot before/after each measured operation on the held pooled connection; do not
    // assume the backend statistics counter begins at zero when this context borrows it.
    private static Task<long> ParentUpdates(DbContext db) => db.Database.SqlQueryRaw<long>("SELECT n_tup_upd AS \"Value\" FROM pg_stat_xact_user_tables WHERE relid='public.\"MatchParticipants\"'::regclass").SingleAsync();
    private async Task<MatchParticipant[]> SeedAsync(int count, bool legacyRunes = false)
    {
        await using var db = Db(); var rows = BuildParticipants(count, legacyRunes);
        db.MatchParticipants.AddRange(rows); await db.SaveChangesAsync(); return rows;
    }
    private static MatchParticipant[] BuildParticipants(int count, bool legacyRunes = false)
    {
        var rows = new List<MatchParticipant>(); Match? match = null;
        for (var index = 0; index < count; index++)
        {
            if (index % 10 == 0) match = new Match { Id=Guid.NewGuid(), MatchId=$"NA1_{Guid.NewGuid():N}", MatchDate=100000+index, Duration=1800, QueueId=420, QueueFamily="RANKED_SOLO_DUO", Patch="88.1", Status=FetchStatus.Success };
            var player = new Summoner { Id=Guid.NewGuid(), Puuid=Guid.NewGuid().ToString(), PlatformRegion="NA1", Region="AMERICAS", UpdatedAt=DateTime.UtcNow };
            var row = new MatchParticipant { Id=Guid.NewGuid(), Match=match!, Summoner=player, ParticipantId=index%10+1, TeamId=index%10<5?100:200, ChampionId=266, Win=true };
            row.Items=Enumerable.Range(0,7).Select(slot=>new MatchParticipantItem { SlotIndex=slot, ItemId=100+slot, PatchVersion="88.1" }).ToList();
            row.Runes=legacyRunes ? new[] {8005,8014,8100,8112,8200,8300}.Select(id=>new MatchParticipantRune { RuneId=id, PatchVersion="88.1" }).ToList() : StructuredRunes(row.Id);
            rows.Add(row);
        }
        return rows.ToArray();
    }
    private static List<MatchParticipantRune> StructuredRunes(Guid id) => new[] {8005,9111,9104,8014,8473,8451,5005,5008,5002}.Select((rune,index)=>new MatchParticipantRune
    { MatchParticipantId=id, RuneId=rune, PatchVersion="88.1", SelectionTree=index<4?RuneSelectionTree.Primary:index<6?RuneSelectionTree.Secondary:RuneSelectionTree.StatShards,
      SelectionIndex=index<4?index:index<6?index-4:index-6, StyleId=index<4?8000:index<6?8400:0 }).ToList();
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Reader(IDistributedCache wire) => fixture.Factory.WithWebHostBuilder(builder=>builder.ConfigureTestServices(services=>
    { services.RemoveAll<IDistributedCache>(); services.AddSingleton(wire); }));
    private static async Task<JsonNode> ReadAsync(HttpClient client, Guid summoner, int pageSize)
    {
        using var response=await client.GetAsync($"/api/lol/summoners/{summoner}/matches/recent?pageSize={pageSize}");
        var body=await response.Content.ReadAsStringAsync(); response.StatusCode.Should().Be(HttpStatusCode.OK,body);
        return JsonNode.Parse(body)!["items"]![0]!;
    }
    private sealed class WireCache(IDistributedCache inner) : IDistributedCache
    {
        public byte[]? Get(string key)=>inner.Get(key);
        public Task<byte[]?> GetAsync(string key,CancellationToken token=default)=>inner.GetAsync(key,token);
        public void Set(string key,byte[] value,DistributedCacheEntryOptions options)=>inner.Set(key,value,options);
        public Task SetAsync(string key,byte[] value,DistributedCacheEntryOptions options,CancellationToken token=default)=>inner.SetAsync(key,value,options,token);
        public void Remove(string key)=>inner.Remove(key);
        public Task RemoveAsync(string key,CancellationToken token=default)=>inner.RemoveAsync(key,token);
        public void Refresh(string key)=>inner.Refresh(key);
        public Task RefreshAsync(string key,CancellationToken token=default)=>inner.RefreshAsync(key,token);
    }
    private sealed class WriteRecorder : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,CommandEventData eventData,InterceptionResult<DbDataReader> result,CancellationToken cancellationToken=default)
        { Commands.Enqueue(command.CommandText); return base.ReaderExecutingAsync(command,eventData,result,cancellationToken); }
    }
}
