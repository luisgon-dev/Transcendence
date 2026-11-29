using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.WebAPI.Security;

namespace Transcendence.WebAPI.Controllers;

[ApiController]
[Route("api/lol/summoners/{summonerId:guid}/coaching")]
[EnableRateLimiting("expensive-read")]
[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
public sealed class CoachingController(ICoachingService coaching, ICoachingGoalService goals) : ControllerBase
{
    [HttpGet(Name = "GetCoachingDashboard")]
    [ProducesResponseType(typeof(CoachingDashboardResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCoachingDashboard([FromRoute] Guid summonerId, [FromQuery] int? championId = null,
        [FromQuery] string? role = null, [FromQuery] string? rankTier = null, [FromQuery] int window = 20,
        CancellationToken ct = default)
    {
        try
        {
            var result = await coaching.GetDashboardAsync(summonerId, new CoachingFilters(championId, role, rankTier, window), ct);
            if (result is null) return NotFound();
            Response.Headers.CacheControl = "public, max-age=60, stale-while-revalidate=120";
            return Ok(result);
        }
        catch (ArgumentException ex) { return Problem(title: "Invalid coaching filters", detail: ex.Message, statusCode: 400); }
    }

    [HttpGet("matches/{matchId}", Name = "GetCoachingMatchReview")]
    [ProducesResponseType(typeof(CoachingMatchReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCoachingMatchReview([FromRoute] Guid summonerId, [FromRoute] string matchId,
        CancellationToken ct = default)
    {
        try
        {
            var result = await coaching.GetMatchReviewAsync(summonerId, matchId, ct);
            if (result is null) return NotFound();
            Response.Headers.CacheControl = result.Status == "ready" ? "public, max-age=60, stale-while-revalidate=120" : "no-store";
            return Ok(result);
        }
        catch (ArgumentException ex) { return Problem(title: "Invalid match", detail: ex.Message, statusCode: 400); }
    }

    [HttpGet("goals", Name = "GetCoachingGoals")]
    [Authorize(Policy = AuthPolicies.UserOnly)]
    [ProducesResponseType(typeof(IReadOnlyList<CoachingGoalResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCoachingGoals([FromRoute] Guid summonerId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var result = await goals.GetGoalsAsync(userId, summonerId, ct);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpPost("goals", Name = "SaveCoachingGoal")]
    [Authorize(Policy = AuthPolicies.UserOnly)]
    [ProducesResponseType(typeof(CoachingGoalResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveCoachingGoal([FromRoute] Guid summonerId, [FromBody] SaveCoachingGoalRequest request,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var result = await goals.SaveAsync(userId, summonerId, request, ct);
            return result is null ? NotFound() : Ok(result);
        }
        catch (ArgumentException ex) { return Problem(title: "Invalid practice goal", detail: ex.Message, statusCode: 400); }
    }

    [HttpDelete("goals/{goalId:guid}", Name = "DeleteCoachingGoal")]
    [Authorize(Policy = AuthPolicies.UserOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteCoachingGoal([FromRoute] Guid summonerId, [FromRoute] Guid goalId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await goals.DeleteAsync(userId, summonerId, goalId, ct) ? NoContent() : NotFound();
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
