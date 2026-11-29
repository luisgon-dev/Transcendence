using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Transcendence.Service.Core.Services.Draft;
using Transcendence.WebAPI.Security;

namespace Transcendence.WebAPI.Controllers;

[ApiController]
[Route("api/users/me/draft")]
[Authorize(Policy = AuthPolicies.UserOnly)]
[EnableRateLimiting("expensive-read")]
public sealed class UserDraftController(DraftPersonalService drafts) : ControllerBase
{
    [HttpGet("pool", Name = "GetDraftPersonalPool")]
    [ProducesResponseType(typeof(DraftPersonalPoolResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<DraftPersonalPoolResponse>> Pool(CancellationToken ct)
    {
        if (!TryGetUser(out var userId)) return Unauthorized();
        Response.Headers.CacheControl = "private, no-store";
        return Ok(await drafts.ReadPoolAsync(userId, ct));
    }

    [HttpGet("scenarios", Name = "GetDraftScenarios")]
    [ProducesResponseType(typeof(IReadOnlyList<DraftScenarioDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<DraftScenarioDto>>> List(CancellationToken ct)
    {
        if (!TryGetUser(out var userId)) return Unauthorized();
        Response.Headers.CacheControl = "private, no-store";
        return Ok(await drafts.ReadScenariosAsync(userId, ct));
    }

    [HttpPost("scenarios", Name = "CreateDraftScenario")]
    [RequestSizeLimit(32768)]
    [ProducesResponseType(typeof(DraftScenarioDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DraftScenarioDto>> Create([FromBody] DraftScenarioWriteRequest request, CancellationToken ct)
    {
        if (!TryGetUser(out var userId)) return Unauthorized();
        try
        {
            var created = await drafts.CreateAsync(userId, request, ct);
            return created == null
                ? Problem(title: "Scenario limit reached", detail: "Remove an old scenario before saving another (maximum 50).", statusCode: 409)
                : Ok(created);
        }
        catch (ArgumentException ex) { return ValidationProblem(detail: ex.Message); }
    }

    [HttpPut("scenarios/{id:guid}", Name = "UpdateDraftScenario")]
    [RequestSizeLimit(32768)]
    [ProducesResponseType(typeof(DraftScenarioDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DraftScenarioDto>> Update(
        [FromRoute] Guid id, [FromBody] DraftScenarioWriteRequest request, CancellationToken ct)
    {
        if (!TryGetUser(out var userId)) return Unauthorized();
        try
        {
            var result = await drafts.UpdateAsync(userId, id, request, ct);
            return result.Status switch
            {
                "SAVED" => Ok(result.Scenario),
                "NOT_FOUND" => Problem(title: "Scenario not found", statusCode: 404),
                _ => Problem(title: "Scenario has changed",
                    detail: "Reload the saved scenario before overwriting another revision.", statusCode: 409)
            };
        }
        catch (ArgumentException ex) { return ValidationProblem(detail: ex.Message); }
    }

    [HttpDelete("scenarios/{id:guid}", Name = "DeleteDraftScenario")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete([FromRoute] Guid id, CancellationToken ct)
    {
        if (!TryGetUser(out var userId)) return Unauthorized();
        return await drafts.DeleteAsync(userId, id, ct)
            ? NoContent() : Problem(title: "Scenario not found", statusCode: 404);
    }

    private bool TryGetUser(out Guid userId) => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
