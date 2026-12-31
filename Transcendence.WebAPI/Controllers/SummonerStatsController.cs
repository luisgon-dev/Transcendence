using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.RiotApi.DTOs;
using Transcendence.WebAPI.Models.Stats;

namespace Transcendence.WebAPI.Controllers;

[ApiController]
[Route("api/lol/summoners/{summonerId:guid}")]
[EnableRateLimiting("expensive-read")]
[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
public class SummonerStatsController(
    ISummonerStatsService statsService,
    ISummonerMatchHistoryService matchHistoryService) : ControllerBase
{
    /// <summary>
    ///     Gets overall statistics for a summoner.
    /// </summary>
    [HttpGet("stats/overview")]
    [ProducesResponseType(typeof(SummonerOverviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetOverview([FromRoute] Guid summonerId, [FromQuery] int recent = 20,
        CancellationToken ct = default)
    {
        var result = await statsService.GetSummonerOverviewAsync(summonerId, recent, ct);
        var dto = new SummonerOverviewDto(
            result.SummonerId,
            result.TotalMatches,
            result.Wins,
            result.Losses,
            result.WinRate,
            result.AvgKills,
            result.AvgDeaths,
            result.AvgAssists,
            result.KdaRatio,
            result.AvgCsPerMin,
            result.AvgVisionScore,
            result.AvgDamageToChamps,
            result.AvgGameDurationMin,
            result.RecentPerformance.Select(p => new RecentPerformanceDto(p.MatchId, p.Win, p.Kills, p.Deaths,
                p.Assists, p.CsPerMin, p.VisionScore, p.DamageToChamps)).ToList()
        );
        return Ok(dto);
    }

    /// <summary>
    ///     Gets top champion stats for a summoner.
    /// </summary>
    [HttpGet("stats/champions")]
    [ProducesResponseType(typeof(List<ChampionStatDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetChampionStats([FromRoute] Guid summonerId, [FromQuery] int top = 10,
        CancellationToken ct = default)
    {
        var result = await statsService.GetChampionStatsAsync(summonerId, top, ct);
        var dto = result.Select(x => new ChampionStatDto(
            x.ChampionId,
            x.Games,
            x.Wins,
            x.Losses,
            x.WinRate,
            x.AvgKills,
            x.AvgDeaths,
            x.AvgAssists,
            x.KdaRatio,
            x.AvgCsPerMin,
            x.AvgVisionScore,
            x.AvgDamageToChamps
        )).ToList();
        return Ok(dto);
    }

    /// <summary>
    ///     Gets saved Solo/Duo totals by champion and lane, split between this season and earlier games.
    /// </summary>
    [HttpGet("stats/champion-pool")]
    [ProducesResponseType(typeof(SummonerChampionPool), StatusCodes.Status200OK)]
    public async Task<ActionResult<SummonerChampionPool>> GetChampionPool(
        [FromRoute] Guid summonerId, CancellationToken ct = default) =>
        Ok(await statsService.GetChampionPoolAsync(summonerId, ct));

    /// <summary>Gets daily activity and personal records in the active season's saved ranked Solo/Duo games.</summary>
    [HttpGet("stats/season-recap")]
    [ProducesResponseType(typeof(SummonerSeasonRecap), StatusCodes.Status200OK)]
    public async Task<ActionResult<SummonerSeasonRecap>> GetSeasonRecap(
        [FromRoute] Guid summonerId, CancellationToken ct = default) =>
        Ok(await statsService.GetSeasonRecapAsync(summonerId, ct));

    /// <summary>
    ///     Returns meetings with another player among the first player's last 100 eligible team matches.
    /// </summary>
    [HttpGet("stats/shared-games/{otherId:guid}")]
    [ProducesResponseType(typeof(IReadOnlyList<SharedGame>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyList<SharedGame>>> GetSharedGames(
        [FromRoute] Guid summonerId, [FromRoute] Guid otherId, CancellationToken ct = default)
    {
        if (summonerId == otherId || summonerId == Guid.Empty || otherId == Guid.Empty)
            return BadRequest();
        return Ok(await statsService.GetSharedGamesAsync(summonerId, otherId, ct));
    }

    /// <summary>
    ///     Gets role breakdown for a summoner.
    /// </summary>
    [HttpGet("stats/roles")]
    [ProducesResponseType(typeof(List<RoleStatDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetRoleBreakdown([FromRoute] Guid summonerId, CancellationToken ct = default)
    {
        var result = await statsService.GetRoleBreakdownAsync(summonerId, ct);
        var dto = result.Select(r => new RoleStatDto(r.Role, r.Games, r.Wins, r.Losses, r.WinRate)).ToList();
        return Ok(dto);
    }

    /// <summary>
    ///     Gets recorded rank snapshots (LP/tier progression) for a summoner, oldest first.
    /// </summary>
    [HttpGet("stats/rank-history")]
    [ProducesResponseType(typeof(List<RankHistoryEntryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetRankHistory([FromRoute] Guid summonerId,
        [FromQuery] string? queueType = null, CancellationToken ct = default)
    {
        var result = await statsService.GetRankHistoryAsync(summonerId, queueType, ct);
        var dto = result.Select(r => new RankHistoryEntryDto(
            r.QueueType,
            r.Tier,
            r.RankNumber,
            r.LeaguePoints,
            r.Wins,
            r.Losses,
            r.DateRecorded
        )).ToList();
        return Ok(dto);
    }

    /// <summary>
    ///     Gets recent matches for a summoner with pagination.
    /// </summary>
    [HttpGet("matches/recent")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(PagedResultDto<RecentMatchSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetRecentMatches([FromRoute] Guid summonerId, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, [FromQuery] string? queueFamily = null,
        [FromQuery] List<int>? queueIds = null, [FromQuery] int? championId = null,
        [FromQuery] string? role = null, [FromQuery] string? sort = null, CancellationToken ct = default)
    {
        var lane = role?.Trim().ToUpperInvariant();
        if (lane is "" or "ALL") lane = null;
        if (lane is not (null or "TOP" or "JUNGLE" or "MIDDLE" or "BOTTOM" or "UTILITY"))
            return Problem(statusCode: 400, detail: "Choose TOP, JUNGLE, MIDDLE, BOTTOM, UTILITY or ALL.");

        RecentMatchSort? order = sort?.Trim().ToUpperInvariant() switch
        {
            null or "" or "DATE_DESC" => RecentMatchSort.Date,
            "KDA_DESC" => RecentMatchSort.Kda,
            "DMG_DESC" or "DAMAGE_DESC" => RecentMatchSort.Damage,
            _ => null
        };
        if (order == null)
            return Problem(statusCode: 400, detail: "Choose DATE_DESC, KDA_DESC or DMG_DESC.");

        var result = await matchHistoryService.GetRecentMatchesAsync(
            summonerId,
            page,
            pageSize,
            queueFamily,
            queueIds,
            championId,
            includeFacets: true,
            ct,
            new RecentMatchSelection(lane, order.Value));
        var dto = new PagedResultDto<RecentMatchSummaryDto>(
            result.Items.Select(m => new RecentMatchSummaryDto(
                m.MatchId,
                m.MatchDate,
                m.DurationSeconds,
                m.QueueId,
                m.QueueType,
                m.Win,
                m.ChampionId,
                m.TeamPosition,
                m.Kills,
                m.Deaths,
                m.Assists,
                m.VisionScore,
                m.DamageToChamps,
                m.CsPerMin,
                m.SummonerSpell1Id,
                m.SummonerSpell2Id,
                m.Items,
                new MatchRuneSummaryDto(m.Runes.PrimaryStyleId, m.Runes.SubStyleId, m.Runes.KeystoneId),
                new MatchRuneDetailDto(
                    m.RunesDetail.PrimaryStyleId,
                    m.RunesDetail.SubStyleId,
                    m.RunesDetail.PrimarySelections,
                    m.RunesDetail.SubSelections,
                    m.RunesDetail.StatShards),
                m.Performance,
                m.EarlyEnd,
                m.SummaryOnly
            )).ToList(),
            result.Page,
            result.PageSize,
            result.TotalCount,
            result.TotalPages,
            result.Facets == null
                ? null
                : new MatchHistoryFacetsDto(
                    result.Facets.Queues
                        .Select(value => new MatchHistoryQueueFacetDto(
                            value.QueueId,
                            value.QueueType,
                            value.QueueFamily))
                        .ToList(),
                    result.Facets.ChampionIds),
            result.Totals
        );
        return Ok(dto);
    }

    /// <summary>
    ///     Gets full match details including all participants with items, runes, and spells.
    /// </summary>
    /// <param name="summonerId">The summoner ID (provides RESTful context for the match)</param>
    /// <param name="matchId">The Riot match ID (e.g., "NA1_1234567890")</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Full match details with all 10 participants</returns>
    [HttpGet("matches/{matchId}")]
    [ProducesResponseType(typeof(MatchDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetMatchDetail(
        [FromRoute] Guid summonerId,
        [FromRoute] string matchId,
        CancellationToken ct = default)
    {
        var result = await matchHistoryService.GetMatchDetailAsync(matchId, ct);
        if (result == null)
            return NotFound();

        return Ok(result);
    }

    /// <summary>
    ///     Gets complete 5v5 team gold and XP at the available observation times.
    /// </summary>
    [HttpGet("matches/{matchId}/timeline")]
    [ProducesResponseType(typeof(MatchTimelineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetMatchTimeline(
        [FromRoute] Guid summonerId,
        [FromRoute] string matchId,
        CancellationToken ct = default)
    {
        var result = await matchHistoryService.GetMatchTimelineAsync(matchId, ct);
        if (result == null)
            return NotFound();

        return Ok(result);
    }
}
