using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Transcendence.Service.Core.Services.Draft;
using Transcendence.WebAPI.Security;

namespace Transcendence.WebAPI.Controllers;

[ApiController]
[Route("api/lol/draft")]
[EnableRateLimiting("expensive-read")]
[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
public sealed class DraftController(
    DraftEvidenceReader evidence,
    DraftAnalysisService analysis,
    DraftBuildService builds) : ControllerBase
{
    [HttpGet("catalog", Name = "GetDraftCatalog")]
    [ProducesResponseType(typeof(DraftCatalogResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DraftCatalogResponse>> Catalog(
        [FromQuery] string? rankTier, [FromQuery] string? region, [FromQuery] string? patch, CancellationToken ct)
    {
        try { return Ok(await evidence.ReadCatalogAsync(rankTier, region, patch, ct)); }
        catch (ArgumentException ex) { return ValidationProblem(detail: ex.Message); }
    }

    [HttpPost("analyze", Name = "AnalyzeDraft")]
    [Authorize(Policy = AuthPolicies.AppOrUser)]
    [RequestSizeLimit(32768)]
    [ProducesResponseType(typeof(DraftAnalysisResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DraftAnalysisResponse>> Analyze([FromBody] DraftAnalysisRequest request, CancellationToken ct)
    {
        try { return Ok(await analysis.AnalyzeAsync(request, ct)); }
        catch (ArgumentException ex) { return ValidationProblem(detail: ex.Message); }
    }

    [HttpGet("build/{championId:int}", Name = "GetDraftBuild")]
    [ProducesResponseType(typeof(DraftBuildResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DraftBuildResponse>> Build(
        [FromRoute] int championId, [FromQuery] string? role,
        [FromQuery] int? opponentChampionId = null,
        [FromQuery] string? rankTier = null,
        [FromQuery] string? region = null,
        [FromQuery] string? patch = null,
        [FromQuery] int[]? enemyChampionIds = null,
        [FromQuery] string[]? enemyRoles = null,
        [FromQuery] string section = "items",
        [FromQuery] string mode = "supported",
        [FromQuery] int[]? itemPath = null,
        [FromQuery] int[]? runeSelections = null,
        CancellationToken ct = default)
    {
        try
        {
            enemyChampionIds ??= [];
            enemyRoles ??= [];
            if (enemyChampionIds.Length > 5 || (enemyRoles.Length != 0 && enemyRoles.Length != enemyChampionIds.Length))
                throw new ArgumentException("Provide up to five enemy champions and an optional role for each.");
            var enemies = enemyChampionIds.Select((id, index) =>
                new DraftPick(id, enemyRoles.Length == 0 || enemyRoles[index] == "UNKNOWN" ? null : enemyRoles[index])).ToArray();
            return Ok(await builds.ReadAsync(championId, role, opponentChampionId, rankTier, region, patch, enemies,
                section, mode, itemPath ?? [], runeSelections ?? [], ct));
        }
        catch (ArgumentException ex) { return ValidationProblem(detail: ex.Message); }
    }
}
