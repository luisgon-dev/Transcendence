using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Transcendence.Data;
using Transcendence.Data.Models.Auth;
using Transcendence.Data.Models.LoL.Match;

namespace Transcendence.Service.Core.Services.Draft;

public sealed class DraftPersonalService(TranscendenceContext db, DraftEvidenceReader evidence)
{
    private const int MaximumScenarios = 50;
    private const int RecentHistoryLimit = 150;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<DraftPersonalPoolResponse> ReadPoolAsync(Guid userId, CancellationToken ct)
    {
        var link = await db.UserRiotAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.UserAccountId == userId, ct);
        if (link == null) return new(false, false, 0, RecentHistoryLimit, null, null, [], []);
        var ids = await db.Summoners.AsNoTracking().Where(x => x.Puuid == link.Puuid)
            .Select(x => x.Id).Take(32).ToArrayAsync(ct);
        if (ids.Length == 0) return new(true, false, 0, RecentHistoryLimit, null, null, [], []);
        var durable = await db.SummonerMatchFacts.AsNoTracking().Where(x => ids.Contains(x.SummonerId) &&
                x.QueueId == 420 && x.CountsTowardRankedTotal && x.DurationSeconds >= 300)
            .OrderByDescending(x => x.MatchDate).ThenBy(x => x.MatchId).Take(RecentHistoryLimit)
            .Select(x => new PoolMatch(x.MatchId, x.MatchDate, x.ChampionId, x.TeamPosition, x.Win)).ToListAsync(ct);
        var raw = await db.MatchParticipants.AsNoTracking().Where(x => ids.Contains(x.SummonerId) &&
                x.Match.Status == FetchStatus.Success && (x.Match.QueueId == 420 ||
                    (x.Match.QueueId == 0 && x.Match.QueueType == "420")) &&
                x.Match.Duration >= 300 && x.GameEndedInEarlySurrender != true && x.TeamEarlySurrendered != true)
            .OrderByDescending(x => x.Match.MatchDate).ThenBy(x => x.Match.MatchId).Take(RecentHistoryLimit)
            .Select(x => new PoolMatch(x.Match.MatchId, x.Match.MatchDate, x.ChampionId, x.TeamPosition, x.Win)).ToListAsync(ct);
        var matches = durable.Concat(raw).GroupBy(x => x.MatchId).Select(g => g.First())
            .OrderByDescending(x => x.MatchDate).ThenBy(x => x.MatchId).Take(RecentHistoryLimit).ToArray();
        var entries = matches.Where(x => x.ChampionId > 0 && x.Role != null && DraftRequestValidator.Roles.Contains(x.Role))
            .GroupBy(x => (x.ChampionId, x.Role)).Select(g => new DraftPoolEntry(g.Key.ChampionId, g.Key.Role!,
                g.Count(), g.Count(x => x.Win), (double)g.Count(x => x.Win) / g.Count(), g.Max(x => x.MatchDate)))
            .OrderByDescending(x => x.Games).ThenByDescending(x => x.LastPlayedAt).ThenBy(x => x.ChampionId).ToArray();
        var roles = entries.GroupBy(entry => entry.Role).Select(group =>
        {
            var games = group.Sum(entry => entry.Games);
            return new DraftPoolRoleHistory(group.Key, games, group.Count(),
                (double)group.OrderByDescending(entry => entry.Games).Take(3).Sum(entry => entry.Games) / games,
                group.Count(entry => entry.Games < 3));
        }).OrderByDescending(entry => entry.AssignedGames).ThenBy(entry => entry.Role).ToArray();
        return new(true, matches.Length > 0, matches.Length, RecentHistoryLimit,
            matches.LastOrDefault()?.MatchDate, matches.FirstOrDefault()?.MatchDate, entries, roles);
    }

    public async Task<IReadOnlyList<DraftScenarioDto>> ReadScenariosAsync(Guid userId, CancellationToken ct) =>
        (await db.Set<DraftSavedScenario>().AsNoTracking().Where(x => x.UserAccountId == userId)
            .OrderByDescending(x => x.UpdatedAtUtc).ThenBy(x => x.Id).Take(MaximumScenarios).ToListAsync(ct))
            .Select(ToDto).ToArray();

    public async Task<DraftScenarioDto?> CreateAsync(Guid userId, DraftScenarioWriteRequest input, CancellationToken ct)
    {
        var (name, draft) = await ValidateScenarioAsync(input, ct);
        var json = JsonSerializer.Serialize(draft, JsonOptions);
        var now = DateTime.UtcNow;
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({userId.ToString("D")}, 790212))", ct);
        if (await db.Set<DraftSavedScenario>().CountAsync(x => x.UserAccountId == userId, ct) >= MaximumScenarios)
            return null;
        var row = new DraftSavedScenario
        {
            Id = Guid.NewGuid(), UserAccountId = userId, Name = name, DraftJson = json,
            Revision = Guid.NewGuid(), CreatedAtUtc = now, UpdatedAtUtc = now
        };
        db.Add(row);
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return ToDto(row);
    }

    public async Task<ScenarioUpdateResult> UpdateAsync(Guid userId, Guid id, DraftScenarioWriteRequest input, CancellationToken ct)
    {
        var row = await db.Set<DraftSavedScenario>().FirstOrDefaultAsync(x => x.Id == id && x.UserAccountId == userId, ct);
        if (row == null) return new("NOT_FOUND", null);
        if (input.Revision == null || input.Revision != row.Revision) return new("CONFLICT", null);
        var (name, draft) = await ValidateScenarioAsync(input, ct);
        row.Name = name;
        row.DraftJson = JsonSerializer.Serialize(draft, JsonOptions);
        row.Revision = Guid.NewGuid();
        row.UpdatedAtUtc = DateTime.UtcNow;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new("CONFLICT", null); }
        return new("SAVED", ToDto(row));
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct)
    {
        var row = await db.Set<DraftSavedScenario>().FirstOrDefaultAsync(x => x.Id == id && x.UserAccountId == userId, ct);
        if (row == null) return false;
        db.Remove(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return false; }
        return true;
    }

    private async Task<(string Name, DraftAnalysisRequest Draft)> ValidateScenarioAsync(DraftScenarioWriteRequest input, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new ArgumentException("Choose a scenario name between 1 and 80 characters.");
        var draft = DraftRequestValidator.Normalize(input.Draft);
        var catalog = await evidence.ReadCatalogAsync(draft.RankTier, draft.Region, draft.Patch, ct);
        if (catalog.Champions.Count == 0) throw new ArgumentException("Champion metadata is not available. Try again shortly.");
        DraftRequestValidator.ValidateCatalog(draft, catalog.Champions.Select(x => x.ChampionId).ToHashSet());
        if (JsonSerializer.Serialize(draft, JsonOptions).Length > 8192) throw new ArgumentException("The saved draft is too large.");
        return (name, draft);
    }

    private static DraftScenarioDto ToDto(DraftSavedScenario row) => new(row.Id, row.Name,
        JsonSerializer.Deserialize<DraftAnalysisRequest>(row.DraftJson, JsonOptions) ??
            throw new InvalidDataException("Saved draft is invalid."),
        row.Revision, row.CreatedAtUtc, row.UpdatedAtUtc);

    public sealed record ScenarioUpdateResult(string Status, DraftScenarioDto? Scenario);
    private sealed record PoolMatch(string MatchId, long MatchDate, int ChampionId, string? Role, bool Win);
}
