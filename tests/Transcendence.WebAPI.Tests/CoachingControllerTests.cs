using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Transcendence.Service.Core.Services.Coaching;
using Transcendence.WebAPI.Controllers;

namespace Transcendence.WebAPI.Tests;

public sealed class CoachingControllerTests
{
    [Fact]
    public async Task GoalsRequireUserAndForwardOnlyClaimIdentity()
    {
        var goalService = new Mock<ICoachingGoalService>(MockBehavior.Strict);
        var controller = Build(Mock.Of<ICoachingService>(), goalService.Object);
        var player = Guid.NewGuid(); var user = Guid.NewGuid(); var goal = Guid.NewGuid();
        (await controller.GetCoachingGoals(player, CancellationToken.None)).Should().BeOfType<UnauthorizedResult>();
        (await controller.SaveCoachingGoal(player, new("csAt15", 100), CancellationToken.None)).Should().BeOfType<UnauthorizedResult>();
        (await controller.DeleteCoachingGoal(player, goal, CancellationToken.None)).Should().BeOfType<UnauthorizedResult>();
        goalService.VerifyNoOtherCalls();

        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test"));
        goalService.Setup(service => service.GetGoalsAsync(user, player, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        goalService.Setup(service => service.DeleteAsync(user, player, goal, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        (await controller.GetCoachingGoals(player, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
        (await controller.DeleteCoachingGoal(player, goal, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
        goalService.VerifyAll();
    }

    [Fact]
    public async Task ReviewReturnsPendingWithoutCacheAndDoesNotInventUnknownMatch()
    {
        var coachingService = new Mock<ICoachingService>(); var id = Guid.NewGuid();
        var summary = new CoachingGameSummary("NA1_1", 1_700_000_000_000, "16.22", "NA1", 103, "MIDDLE", 1800,
            true, 3, 1, 4, false, false, null, "Unknown", null);
        var pending = new CoachingMatchReviewResponse("pending", summary, false, false, null, null, 0, null, [], [], [], [], [], []);
        coachingService.Setup(service => service.GetMatchReviewAsync(id, summary.MatchId, It.IsAny<CancellationToken>())).ReturnsAsync(pending);
        var controller = Build(coachingService.Object, Mock.Of<ICoachingGoalService>());
        (await controller.GetCoachingMatchReview(id, summary.MatchId, CancellationToken.None)).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeSameAs(pending);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        (await controller.GetCoachingMatchReview(id, "NA1_missing", CancellationToken.None)).Should().BeOfType<NotFoundResult>();
    }

    private static CoachingController Build(ICoachingService coaching, ICoachingGoalService goals) => new(coaching, goals)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };
}
