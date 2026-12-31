using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Operations;
using Transcendence.Service.Core.Services.RiotApi;
using Transcendence.Service.Core.Services.StaticData.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

internal sealed record ChampionBuildParticipant(Guid Id, bool Win, Guid MatchGuid, int ParticipantId,
    int SummonerSpell1Id, int SummonerSpell2Id, List<int> Items, List<StoredRuneSelection> Runes);

internal static class ChampionBuildSelections
{
    internal static async Task<(ILookup<Guid, int> Items, ILookup<Guid, StoredRuneSelection> Runes)> ReadAsync(
        TranscendenceContext db, IEnumerable<Guid> participantIds, int pageSize, CancellationToken ct, ChampionBuildReadBudget? budget = null)
    {
        var items = new List<(Guid Id, int Item)>();
        var runes = new List<(Guid Id, StoredRuneSelection Rune)>();
        foreach (var ids in participantIds.Order().Chunk(pageSize))
        {
            var itemPage = await ChampionBuildReadBudget.ReadAsync(budget, token => db.MatchParticipantItems.IgnoreQueryFilters().AsNoTracking().Where(i => ids.Contains(i.MatchParticipantId))
                .OrderBy(i => i.MatchParticipantId).ThenBy(i => i.SlotIndex)
                .Select(i => new { i.MatchParticipantId, i.ItemId }).ToListAsync(token), ct);
            items.AddRange(itemPage.Select(i => (i.MatchParticipantId, i.ItemId)));
            var runePage = await ChampionBuildReadBudget.ReadAsync(budget, token => db.MatchParticipantRunes.IgnoreQueryFilters().AsNoTracking().Where(r => ids.Contains(r.MatchParticipantId))
                .OrderBy(r => r.MatchParticipantId).ThenBy(r => r.SelectionTree).ThenBy(r => r.SelectionIndex).ThenBy(r => r.RuneId)
                .Select(r => new { r.MatchParticipantId, Rune = new StoredRuneSelection(r.RuneId, r.SelectionTree, r.SelectionIndex, r.StyleId) })
                .ToListAsync(token), ct);
            runes.AddRange(runePage.Select(r => (r.MatchParticipantId, r.Rune)));
        }
        return (items.ToLookup(i => i.Id, i => i.Item), runes.ToLookup(r => r.Id, r => r.Rune));
    }
}

public sealed class ChampionBuildPartition(TranscendenceContext db, ResearchClickHouse store, IOptions<ResearchClickHouseOptions> settings,
    ILogger<ChampionBuildPartition> logger, IAnalyticsPressureGate? pressure = null, IStorageMaintenanceSliceGate? gate = null)
{
    private sealed record SourceRow(Guid Id, Guid MatchGuid, int ParticipantId, bool Win, int Spell1, int Spell2,
        string Region, string[] RankTiers, int[] Items, string Runes);
    private sealed record Publication(int ChampionId, string Role, string Patch, string Generation, SourceRow[] Rows);
    private Publication? active;
    private const string Fields = "Id, MatchGuid, ParticipantId, Win, Spell1, Spell2, Region, RankTiers, Items, Runes";
    private const string Partition = "tuple({champion:Int32},{role:String})";
    private const string Scope = "ChampionId={champion:Int32} AND Role={role:String} AND Patch={patch:String} AND Generation={generation:String}";

    internal bool IsCanary(int champion, string role) =>
        store.Enabled && settings.Value.BuildPartitionChampionId == champion && settings.Value.BuildPartitionRole == role;

    internal async Task WithPublicationAsync(int championId, string role, string patch, Func<Task> compute, CancellationToken ct,
        bool ownsStorageSlice = false)
    {
        if (IsCanary(championId, role) &&
            db.Database.CurrentTransaction == null && (pressure == null || await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct)))
        {
            try
            {
                active = await StorageMaintenanceSlices.RunAsync(ownsStorageSlice ? null : gate, "champion-build-publication",
                    token => PublishAsync(championId, role, patch, token), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or InvalidDataException
                or JsonException or OperationCanceledException or StorageMaintenanceDeferredException)
            {
                logger.LogWarning(e, "Using canonical champion build inputs for {Patch}/{Champion}/{Role}.", patch, championId, role);
            }
        }
        try
        {
            await compute();
        }
        finally
        {
            active = null;
        }
    }

    private async Task<Publication?> PublishAsync(int championId, string role, string patch, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (!await ClickHousePublicationBudget.TryAcquireAsync(db, ct))
            return null;
        var limit = Math.Clamp(settings.Value.BuildPartitionMaxRows, 1, 20000);
        var participants = await db.MatchParticipants.AsNoTracking().OnPatch(patch)
            .ForChampionAnalytics(QueueCatalog.QueueFamilyRankedSoloDuo)
            .Where(p => p.ChampionId == championId && p.TeamPosition == role)
            .Select(p => new { p.Id, p.MatchId, p.SummonerId, p.ParticipantId, p.Win, p.SummonerSpell1Id, p.SummonerSpell2Id,
                p.Match.PlatformRegion }).Take(limit + 1).ToListAsync(ct);
        if (participants.Count == 0 || participants.Count > limit) return null;
        var ids = participants.Select(p => p.Id).ToArray();
        var summoners = participants.Select(p => p.SummonerId).Distinct().ToArray();
        var (items, runes) = await ChampionBuildSelections.ReadAsync(db, ids, 32, ct);
        var ranks = (await db.Ranks.AsNoTracking().InAnalyticsRankQueue(QueueCatalog.QueueFamilyRankedSoloDuo)
            .Where(r => summoners.Contains(r.SummonerId)).Select(r => new { r.SummonerId, r.Tier }).Distinct()
            .ToListAsync(ct)).ToLookup(r => r.SummonerId, r => r.Tier);
        var rows = participants.Select(p => new SourceRow(p.Id, p.MatchId, p.ParticipantId, p.Win, p.SummonerSpell1Id, p.SummonerSpell2Id,
            p.PlatformRegion ?? "", ranks[p.SummonerId].Order(StringComparer.Ordinal).ToArray(), items[p.Id].ToArray(),
            JsonSerializer.Serialize(runes[p.Id]))).ToArray();
        var result = await StoreVerifiedAsync(championId, role, patch, rows, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    internal async Task WithCheckpointAsync(int championId, string role, string patch, IReadOnlyList<ChampionBuildInput> inputs,
        Func<Task> compute, CancellationToken ct)
    {
        if (IsCanary(championId, role) && inputs.Count > 0 && inputs.Count <= Math.Clamp(settings.Value.BuildPartitionMaxRows, 1, 20000) &&
            (pressure == null || await pressure.CanContinueAsync(AnalyticsProjectionMode.Backfill, ct)) &&
            await ClickHousePublicationBudget.TryAcquireAsync(db, ct))
        {
            try
            {
                var rows = inputs.Select(i => new SourceRow(i.Participant.Id, i.Participant.MatchGuid, i.Participant.ParticipantId,
                    i.Participant.Win, i.Participant.SummonerSpell1Id, i.Participant.SummonerSpell2Id, i.Region, i.RankTiers,
                    i.Participant.Items.ToArray(), JsonSerializer.Serialize(i.Participant.Runes))).ToArray();
                active = await StoreVerifiedAsync(championId, role, patch, rows, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
            {
                logger.LogWarning(e, "Using verified PostgreSQL checkpoint for {Patch}/{Champion}/{Role}.", patch, championId, role);
            }
        }
        try { await compute(); }
        finally { active = null; }
    }

    private async Task<Publication> StoreVerifiedAsync(int championId, string role, string patch, SourceRow[] rows, CancellationToken ct)
    {
        var generation = Hash(rows);
        var publication = new Publication(championId, role, patch, generation, rows);
        var parameters = Parameters(publication);
        var existing = await ReadRowsAsync("build_participants_v1", parameters, ct);
        if (existing.Count != rows.Length || Hash(existing) != generation)
        {
            await store.ExecuteAsync("ALTER TABLE research.build_participants_stage_v1 DROP PARTITION " + Partition, ct, parameters);
            var data = string.Join('\n', rows.Select(r => JsonSerializer.Serialize(new
            {
                ChampionId = championId, Role = role, Patch = patch, Generation = generation,
                r.Id, r.MatchGuid, r.ParticipantId, r.Win, r.Spell1, r.Spell2, r.Region, r.RankTiers, r.Items, r.Runes
            })));
            await store.ExecuteAsync("INSERT INTO research.build_participants_stage_v1 FORMAT JSONEachRow", ct, data: data);
            var stored = await ReadRowsAsync("build_participants_stage_v1", parameters, ct);
            if (stored.Count != rows.Length || Hash(stored) != generation)
                throw new InvalidDataException("Staged champion build inputs differ from canonical data.");
            await store.ExecuteAsync("ALTER TABLE research.build_participants_v1 REPLACE PARTITION " + Partition +
                " FROM research.build_participants_stage_v1", ct, parameters);
            await store.ExecuteAsync("ALTER TABLE research.build_participants_stage_v1 DROP PARTITION " + Partition, ct, parameters);
            var published = await ReadRowsAsync("build_participants_v1", parameters, ct);
            if (published.Count != rows.Length || Hash(published) != generation)
                throw new InvalidDataException("Published champion build inputs differ from canonical data.");
        }
        return publication;
    }

    private static string Hash(IEnumerable<SourceRow> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows.OrderBy(r => r.Id)))));

    private static Dictionary<string, string> Parameters(Publication p) => new()
    {
        ["champion"] = p.ChampionId.ToString(CultureInfo.InvariantCulture), ["role"] = p.Role,
        ["patch"] = p.Patch, ["generation"] = p.Generation
    };

    private async Task<List<SourceRow>> ReadRowsAsync(string table, Dictionary<string, string> parameters, CancellationToken ct) =>
        ResearchClickHouse.ReadRows<SourceRow>(await store.ExecuteAsync(
            $"SELECT {Fields} FROM research.{table} WHERE {Scope} ORDER BY Id FORMAT JSONEachRow", ct, parameters));

    internal async Task<List<ChampionBuildParticipant>?> ReadAsync(int champion, string role, string patch, string queue,
        string? region, IReadOnlyList<string>? tiers, CancellationToken ct)
    {
        if (active is not { } p || p.ChampionId != champion || p.Role != role || p.Patch != patch || queue != QueueCatalog.QueueFamilyRankedSoloDuo)
            return null;
        var expected = p.Rows.Where(r => (region == null || region == r.Region) && (tiers == null || r.RankTiers.Any(tiers.Contains)));
        var parameters = Parameters(p);
        parameters["region"] = region ?? "";
        parameters["tiers"] = JsonSerializer.Serialize(tiers ?? []);
        try
        {
            var selected = ResearchClickHouse.ReadRows<SourceRow>(await store.ExecuteAsync(
                "SELECT " + Fields + " FROM research.build_participants_v1 WHERE " + Scope +
                " AND ({region:String}='' OR Region={region:String}) " +
                "AND ({tiers:String}='[]' OR hasAny(RankTiers,JSONExtract({tiers:String},'Array(String)'))) FORMAT JSONEachRow", ct, parameters));
            if (Hash(selected) != Hash(expected))
                throw new InvalidDataException("Champion build scope differs from verified publication.");
            return selected.OrderBy(r => r.Id).Select(r => new ChampionBuildParticipant(r.Id, r.Win, r.MatchGuid, r.ParticipantId, r.Spell1, r.Spell2,
                r.Items.ToList(), JsonSerializer.Deserialize<List<StoredRuneSelection>>(r.Runes)!)).ToList();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(e, "Using canonical champion build scope for {Patch}/{Champion}/{Role}.", patch, champion, role);
            return null;
        }
    }
}
