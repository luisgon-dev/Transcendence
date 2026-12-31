using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Transcendence.Data;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Data.Models.LoL.Match;
using Transcendence.Service.Core.Queries;
using Transcendence.Service.Core.Services.Analytics.Interfaces;
using Transcendence.Service.Core.Services.Analytics.Models;
using Transcendence.Service.Core.Services.StaticData.Models;

namespace Transcendence.Service.Core.Services.Analytics.Implementations;

/// <summary>
/// Raw + stats-backed computation for the pro / high-elo surfaces (pro builds, pro champion playrate, and
/// the public pro roster). Extracted from the original analytics compute service (P10.1) so this domain is
/// a focused unit; win rates / tier lists, builds, and matchups (<see cref="ChampionMatchupComputeService"/>)
/// each have their own service. Behavior is identical to the pre-extraction code — the analytics test suite
/// (raw + raw-vs-stats pro-surface equivalence) is the gate.
/// </summary>
public sealed class ChampionProComputeService : IChampionProComputeService
{
    private readonly TranscendenceContext _context;
    private readonly ChampionAnalyticsComputeOptions _options;
    private readonly ProPlayrateProjection? _projection;

    public ChampionProComputeService(
        TranscendenceContext context,
        IOptions<ChampionAnalyticsComputeOptions> options,
        ProPlayrateProjection? projection = null)
    {
        _context = context;
        _options = options.Value;
        _projection = projection;
    }

    public async Task<ChampionProBuildsResponse> ComputeProBuildsAsync(
        int championId,
        string? region,
        string? role,
        string scope,
        string patch,
        CancellationToken ct,
        Guid[]? participantIdsForPair = null)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? "ALL" : role.Trim().ToUpperInvariant();
        var normalizedScope = NormalizeProScope(scope);

        var participantQuery = ProRosterSource.Games(_context, patch, normalizedRegion, normalizedScope)
            .Where(row => row.Participant.ChampionId == championId);
        if (participantIdsForPair != null)
            participantQuery = participantQuery.Where(row => participantIdsForPair.Contains(row.Participant.Id));
        if (normalizedRole != "ALL")
            participantQuery = participantQuery.Where(row => row.Participant.TeamPosition == normalizedRole);

        // Bound the heavy item/rune collection projection to the most-recent N rows so the wide
        // role=ALL + scope=all + region=ALL pool cannot command-timeout (the surface only renders
        // recent matches + aggregate top-players/common-builds, which a recency window represents).
        var maxParticipantRows = Math.Clamp(_options.ProBuildMaxParticipantRows, 100, int.MaxValue - 1);

        // The filtered, sorted, limited participant read runs once; items and runes are then read by
        // participant id through their primary keys. (As a split query with two collection
        // projections, EF re-ran the whole participant read for each collection.)
        var participants = await participantQuery
            .OrderByDescending(row => row.Participant.Match.MatchDate)
            .ThenByDescending(row => row.Participant.Match.MatchId)
            .ThenBy(row => row.Participant.ParticipantId)
            .Take(maxParticipantRows + 1)
            .Select(row => new
            {
                row.Participant.Id,
                row.Participant.Match.MatchId,
                MatchGuid = row.Participant.Match.Id,
                row.Participant.Match.MatchDate,
                row.Participant.Win,
                row.Participant.ParticipantId,
                row.Participant.SummonerSpell1Id,
                row.Participant.SummonerSpell2Id,
                row.Player.Puuid,
                row.Player.Platform,
                row.Player.PlayerName,
                row.Player.TeamName,
                row.Player.Pro,
                Specialist = row.Player.HighElo ? row.Player.OneTrickChampionId : null,
                GameName = row.Participant.Summoner.Puuid == row.Player.Puuid &&
                           row.Participant.Summoner.PlatformRegion == row.Player.Platform ? row.Participant.Summoner.GameName : null,
                TagLine = row.Participant.Summoner.Puuid == row.Player.Puuid &&
                          row.Participant.Summoner.PlatformRegion == row.Player.Platform ? row.Participant.Summoner.TagLine : null
            })
            .ToListAsync(ct);
        if (participants.Count == 0)
            return new ChampionProBuildsResponse(championId, patch, normalizedRole, normalizedRegion, normalizedScope, [], [], []);

        var limited = participants.Count > maxParticipantRows;
        if (limited) participants.RemoveAt(maxParticipantRows);
        var participantIds = participants.Select(mp => mp.Id).ToList();
        var itemsByParticipant = (await _context.MatchParticipantItems
                .AsNoTracking()
                // The participants above already passed the match filters; re-joining Matches per row
                // through the query filter would only repeat them.
                .IgnoreQueryFilters()
                .Where(item => participantIds.Contains(item.MatchParticipantId))
                .OrderBy(item => item.MatchParticipantId)
                .ThenBy(item => item.SlotIndex)
                .Select(item => new { item.MatchParticipantId, item.ItemId })
                .ToListAsync(ct))
            .ToLookup(item => item.MatchParticipantId, item => item.ItemId);
        var runesByParticipant = (await _context.MatchParticipantRunes
                .AsNoTracking()
                // The participants above already passed the match filters; re-joining Matches per row
                // through the query filter would only repeat them.
                .IgnoreQueryFilters()
                .Where(rune => participantIds.Contains(rune.MatchParticipantId))
                .OrderBy(rune => rune.MatchParticipantId)
                .ThenBy(rune => rune.SelectionTree)
                .ThenBy(rune => rune.SelectionIndex)
                .ThenBy(rune => rune.RuneId)
                .Select(rune => new
                {
                    rune.MatchParticipantId,
                    Rune = new StoredRuneSelection(rune.RuneId, rune.SelectionTree, rune.SelectionIndex, rune.StyleId)
                })
                .ToListAsync(ct))
            .ToLookup(rune => rune.MatchParticipantId, rune => rune.Rune);
        var rows = participants
            .Select(mp => new
            {
                mp.MatchId,
                mp.MatchGuid,
                mp.MatchDate,
                mp.Win,
                mp.ParticipantId,
                mp.SummonerSpell1Id,
                mp.SummonerSpell2Id,
                mp.Puuid,
                Player = new ProPlayerContextDto(mp.Platform, mp.GameName, mp.TagLine, mp.Pro, mp.Specialist),
                mp.PlayerName,
                mp.TeamName,
                mp.GameName,
                mp.TagLine,
                Items = itemsByParticipant[mp.Id].ToList(),
                Runes = runesByParticipant[mp.Id].ToList()
            })
            .ToList();

        var allRuneIds = rows
            .SelectMany(r => r.Runes.Select(x => x.RuneId))
            .Distinct()
            .ToList();

        var runeMetadata = await _context.RuneVersions
            .AsNoTracking()
            .Where(rv => allRuneIds.Contains(rv.RuneId) && rv.PatchVersion == patch)
            .Select(rv => new { rv.RuneId, rv.RunePathId, rv.Slot })
            .ToDictionaryAsync(rv => rv.RuneId, rv => new RuneSelectionMetadata(rv.RunePathId, rv.Slot), ct);

        // Ordered build path + skill orders for the projected pro matches (timeline-derived).
        var proMatchGuids = rows.Select(r => r.MatchGuid).Distinct().ToList();

        var proPurchasesByParticipant = (await _context.MatchParticipantItemPurchases
                .AsNoTracking()
                .Where(p => proMatchGuids.Contains(p.MatchId))
                .Select(p => new { p.MatchId, p.ParticipantId, p.PurchaseIndex, p.ItemId, p.Category })
                .ToListAsync(ct))
            .GroupBy(p => (p.MatchId, p.ParticipantId))
            .ToDictionary(
                g => g.Key,
                g => g.Where(x => x.Category != BuildItemCategory.Starter)
                    .OrderBy(x => x.PurchaseIndex)
                    .Select(x => x.ItemId)
                    .ToList());

        var proSkillByParticipant = (await _context.MatchParticipantSkillOrders
                .AsNoTracking()
                .Where(s => proMatchGuids.Contains(s.MatchId))
                .Select(s => new { s.MatchId, s.ParticipantId, s.Sequence, s.FirstThree, s.MaxOrder })
                .ToListAsync(ct))
            .GroupBy(s => (s.MatchId, s.ParticipantId))
            .ToDictionary(g => g.Key, g => g.First());

        var projectedRows = rows
            .Select(r =>
            {
                var runeInfo = ChampionBuildPathBuilder.BuildRuneInfo(r.Runes, runeMetadata);
                var playerName = !string.IsNullOrWhiteSpace(r.PlayerName)
                    ? r.PlayerName
                    : (r.GameName != null && r.TagLine != null ? $"{r.GameName}#{r.TagLine}" : r.GameName);

                // Covered rows use the cleaned, purchase-ordered path; uncovered rows fall back to the
                // raw inventory cleaned through the same completed-item filter (legacy exclusions) so
                // both branches yield comparable item sets and don't fragment commonBuilds grouping
                // during the timeline-backfill window.
                var orderedItems =
                    proPurchasesByParticipant.TryGetValue((r.MatchGuid, r.ParticipantId), out var purchasePath) && purchasePath.Count > 0
                        ? purchasePath
                        : ChampionBuildPathBuilder.NormalizeCompletedBuildItems(r.Items, ChampionBuildPathBuilder.EmptyItemMetadata, useLegacyFallback: true);

                proSkillByParticipant.TryGetValue((r.MatchGuid, r.ParticipantId), out var skill);

                return new
                {
                    r.MatchId,
                    r.MatchDate,
                    r.Win,
                    PlayerName = playerName,
                    r.TeamName,
                    r.Puuid,
                    r.Player,
                    HasPurchaseOrder = purchasePath is { Count: > 0 },
                    Items = orderedItems,
                    Spell1Id = r.SummonerSpell1Id,
                    Spell2Id = r.SummonerSpell2Id,
                    SkillOrder = skill is not null ? TimelineBuildParser.ReadSkillOrder(championId, skill.Sequence, skill.FirstThree, skill.MaxOrder) : null,
                    RuneInfo = runeInfo
                };
            })
            .ToList();

        var recentMatches = projectedRows
            .OrderByDescending(r => r.MatchDate)
            .ThenByDescending(r => r.MatchId)
            .Take(25)
            .Select(r => new ProMatchBuildDto(
                r.MatchId ?? string.Empty,
                r.PlayerName,
                r.TeamName,
                r.Win,
                r.MatchDate,
                r.Items,
                r.RuneInfo.PrimaryStyleId,
                r.RuneInfo.SubStyleId,
                r.RuneInfo.PrimaryRunes,
                r.RuneInfo.SubRunes,
                r.RuneInfo.StatShards,
                r.Spell1Id,
                r.Spell2Id,
                r.SkillOrder,
                r.Player,
                r.HasPurchaseOrder))
            .ToList();

        var topPlayers = projectedRows
            .GroupBy(r => new { r.Puuid, r.Player.PlatformRegion })
            .Select(g => new ProPlayerSummaryDto(
                g.First().PlayerName,
                g.First().TeamName,
                g.Count(),
                (double)g.Count(x => x.Win) / g.Count(),
                g.First().Player))
            .OrderByDescending(p => p.Games)
            .ThenByDescending(p => p.WinRate)
            .Take(10)
            .ToList();

        // Group by the item set (sorted key) for stable grouping, but display a representative
        // member's purchase-ordered items.
        var commonBuilds = projectedRows
            .Where(r => r.Items.Count > 0)
            .GroupBy(r => string.Join(",", r.Items.OrderBy(i => i)))
            .Select(g => new CommonProBuildDto(
                g.First().Items,
                g.Count(),
                g.Count() > 0 ? (double)g.Count(x => x.Win) / g.Count() : 0.0))
            .OrderByDescending(x => x.Games)
            .ThenByDescending(x => x.WinRate)
            .Take(10)
            .ToList();

        return new ChampionProBuildsResponse(
            championId,
            patch,
            normalizedRole,
            normalizedRegion,
            normalizedScope,
            recentMatches,
            topPlayers,
            commonBuilds,
            ObservedGames: projectedRows.Count,
            ObservedPlayers: projectedRows.Select(r => r.Puuid).Distinct().Count(),
            IsTruncated: limited);
    }

    public async Task<ProChampionPlayrateResponse> ComputeProChampionPlayrateAsync(
        string? region,
        string scope,
        string patch,
        CancellationToken ct)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedScope = NormalizeProScope(scope);

        var rows = await ProRosterSource.Games(_context, patch, normalizedRegion, normalizedScope)
            .GroupBy(row => row.Participant.ChampionId)
            .Select(g => new
            {
                ChampionId = g.Key,
                Games = g.Count(),
                Wins = g.Sum(row => row.Participant.Win ? 1 : 0),
                UniquePlayers = g.Select(row => row.Player.Puuid).Distinct().Count()
            })
            .ToListAsync(ct);

        if (rows.Count == 0)
            return new ProChampionPlayrateResponse(patch, normalizedRegion, normalizedScope, []);

        var champions = rows
            .Select(row => new ProChampionPlayrateDto(
                row.ChampionId,
                row.Games,
                row.Wins,
                row.Games > 0 ? (double)row.Wins / row.Games : 0.0,
                row.UniquePlayers))
            .OrderByDescending(c => c.Games)
            .ThenByDescending(c => c.WinRate)
            .ThenBy(c => c.ChampionId)
            .ToList();

        return new ProChampionPlayrateResponse(patch, normalizedRegion, normalizedScope, champions);
    }

    public async Task<List<ProPlayerDto>> ComputeProRosterAsync(
        string? region,
        CancellationToken ct)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();

        var query = _context.TrackedProSummoners
            .AsNoTracking()
            .Where(x => x.IsActive && x.IsPro);

        if (!string.Equals(normalizedRegion, "ALL", StringComparison.Ordinal))
        {
            var platforms = AnalyticsScopeMath.ResolvePlatformsForRegion(normalizedRegion);
            query = query.Where(x => platforms.Contains(x.PlatformRegion.ToUpper()));
        }

        return await query
            .OrderBy(x => x.ProName ?? x.GameName)
            .Select(x => new ProPlayerDto(
                x.ProName,
                x.TeamName,
                x.PlatformRegion,
                x.GameName,
                x.TagLine))
            .ToListAsync(ct);
    }

    internal static string NormalizeProScope(string? scope) =>
        (scope ?? "pro").Trim().ToLowerInvariant() switch
        {
            "all" => "all",
            "highelo" => "highelo",
            _ => "pro"
        };

    public async Task<ChampionProBuildsResponse> ComputeProBuildsFromStatsAsync(
        int championId,
        string? region,
        string? role,
        string scope,
        string patch,
        CancellationToken ct)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? "ALL" : role.Trim().ToUpperInvariant();
        var normalizedScope = NormalizeProScope(scope);

        // Precomputed only at the all-region scope for a specific role; everything else falls back to live.
        if (normalizedRegion == "ALL" && normalizedRole != "ALL")
        {
            var cached = await ReadProBuildsSnapshotAsync(championId, normalizedRole, normalizedScope, patch, ct);
            if (cached != null) return cached;
        }

        return await ComputeProBuildsAsync(championId, region, role, scope, patch, ct);
    }

    public async Task<ChampionProBuildsResponse?> ReadProBuildsSnapshotAsync(
        int championId, string role, string scope, string patch, CancellationToken ct)
    {
        var key = $"{championId}:{role}:{scope}";
        var payload = await _context.AnalyticsResponseSnapshots.AsNoTracking()
            .Where(x => x.Feature == AnalyticsSnapshotSerialization.ProBuildsFeature && x.ScopeKey == key && x.Patch == patch)
            .Select(x => x.Payload)
            .FirstOrDefaultAsync(ct);
        return payload == null ? null : AnalyticsSnapshotSerialization.Deserialize<ChampionProBuildsResponse>(payload);
    }

    public async Task<ProChampionPlayrateResponse> ComputeProChampionPlayrateFromStatsAsync(
        string? region,
        string scope,
        string patch,
        CancellationToken ct)
    {
        var normalizedRegion = string.IsNullOrWhiteSpace(region) ? "ALL" : region.Trim().ToUpperInvariant();
        var normalizedScope = NormalizeProScope(scope);

        if (normalizedRegion == "ALL")
        {
            var payload = await _context.AnalyticsResponseSnapshots.AsNoTracking()
                .Where(x => x.Feature == AnalyticsSnapshotSerialization.ProPlayrateFeature && x.ScopeKey == normalizedScope && x.Patch == patch)
                .Select(x => x.Payload)
                .FirstOrDefaultAsync(ct);

            if (payload != null)
            {
                var cached = AnalyticsSnapshotSerialization.Deserialize<ProChampionPlayrateResponse>(payload);
                if (cached != null)
                    return cached;
            }
        }

        if (_projection != null && await _projection.ReadAsync(patch, ct) is { } players)
            return ProPlayrateProjection.Aggregate(players, region, scope, patch);
        return await ComputeProChampionPlayrateAsync(region, scope, patch, ct);
    }
}
