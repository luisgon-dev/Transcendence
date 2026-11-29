using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Transcendence.Service.Core.Services.Analytics;
using Transcendence.Service.Core.Services.Analytics.Historical;
using Transcendence.Service.Core.Services.Analytics.Models;

namespace Transcendence.WebAPI.Controllers;

[ApiController]
[Route("api/lol/analytics/history")]
[EnableRateLimiting("expensive-read")]
[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
public sealed class HistoricalResearchController(IHistoricalResearchService service) : ControllerBase
{
    private static readonly HashSet<string> Roles = ["ALL", "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY"];
    private static readonly HashSet<string> Regions = ["ALL", "NA1", "EUW1", "EUN1", "KR", "BR1", "JP1", "LA1", "LA2", "OC1", "RU", "TR1", "SG2", "PH2", "TW2", "VN2", "TH2", "ME1"];

    [HttpGet("catalog", Name = "GetHistoricalResearchCatalog")]
    [ProducesResponseType(typeof(HistoricalResearchCatalog), StatusCodes.Status200OK)]
    public async Task<ActionResult<HistoricalResearchCatalog>> Catalog(CancellationToken ct)
    {
        Response.Headers.CacheControl = "public, max-age=120, stale-while-revalidate=600";
        return Ok(await service.GetCatalogAsync(ct));
    }

    [HttpGet("{championId:int}", Name = "GetHistoricalChampionResearch")]
    [ProducesResponseType(typeof(HistoricalResearchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<HistoricalResearchResponse>> Champion([FromRoute] int championId,
        [FromQuery] string? role = null, [FromQuery] string? region = null, [FromQuery] string? rankTier = null,
        [FromQuery] int window = 12, [FromQuery] string? endingPatch = null,
        [FromQuery] int? opponentChampionId = null, [FromQuery] int? itemId = null, CancellationToken ct = default)
    {
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? "ALL" : role.Trim().ToUpperInvariant();
        var normalizedRegion = AnalyticsRegionCatalog.NormalizeOrDefault(region);
        var normalizedRank = RankTierCatalog.NormalizeScopeToken(rankTier);
        if (championId <= 0 || !Roles.Contains(normalizedRole) || !Regions.Contains(normalizedRegion) ||
            !RankTierCatalog.RankScopeTokens.Contains(normalizedRank) || window is < 2 or > 24 ||
            endingPatch?.Length > 32 || opponentChampionId is <= 0 || itemId is <= 0)
            return BadRequest(new ProblemDetails { Title = "Invalid historical analytics filters", Status = 400,
                Detail = "Choose a champion, valid role/region/rank, and a patch window of 2–24." });
        try
        {
            var response = await service.GetChampionAsync(championId, normalizedRole, normalizedRegion, normalizedRank,
                window, string.IsNullOrWhiteSpace(endingPatch) ? null : endingPatch.Trim(), opponentChampionId, itemId, ct);
            Response.Headers.CacheControl = "public, max-age=120, stale-while-revalidate=600";
            return Ok(response);
        }
        catch (ArgumentException error) when (error.ParamName == nameof(endingPatch))
        {
            return BadRequest(new ProblemDetails { Title = "Unknown patch", Status = 400, Detail = "The requested ending patch has no static patch record." });
        }
    }
}
