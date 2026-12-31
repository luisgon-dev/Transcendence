using FluentAssertions;
using Hangfire;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Hybrid;
using Moq;
using System.Security.Claims;
using Transcendence.Data.Models.LoL.Account;
using Transcendence.Data.Repositories.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Exceptions;
using Transcendence.Service.Core.Services.Analysis.Interfaces;
using Transcendence.Service.Core.Services.Analysis.Models;
using Transcendence.Service.Core.Services.Diagnostics;
using Transcendence.Service.Core.Services.Jobs;
using Transcendence.Service.Core.Services.Refresh.Implementations;
using Transcendence.Service.Core.Services.Summoners.Implementations;
using Transcendence.Service.Core.Services.RiotApi.DTOs;
using Transcendence.WebAPI.Controllers;
using Transcendence.Service.Core.Services.Operations;

namespace Transcendence.WebAPI.Tests;

public class SummonersControllerTests : IDisposable
{
    private readonly ServiceProvider cacheProvider = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
    public void Dispose() => cacheProvider.Dispose();

    [Fact]
    public async Task GetIdentity_ResolvesOnlyTheStoredId_WithoutRanksStatsOrRefresh()
    {
        var repository = new Mock<ISummonerRepository>(MockBehavior.Strict);
        var id = Guid.NewGuid();
        repository.Setup(r => r.FindByRiotIdAsync("NA1", "name", "tag", null, CancellationToken.None))
            .ReturnsAsync(new Summoner { Id = id, PlatformRegion = "NA1", Region = "americas", Puuid = "private" });
        repository.Setup(r => r.FindByRiotIdAsync("NA1", "unknown", "tag", null, CancellationToken.None))
            .ReturnsAsync((Summoner?)null);
        var controller = BuildController(repository.Object, new Mock<IRefreshLockRepository>(MockBehavior.Strict).Object,
            new Mock<IBackgroundJobClient>(MockBehavior.Strict).Object, new Mock<ISummonerStatsService>(MockBehavior.Strict).Object);

        (await controller.GetIdentity("na", "name", "tag", CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(id);
        (await controller.GetIdentity("NA1", "unknown", "tag", CancellationToken.None)).Should().BeOfType<NotFoundResult>();
        (await controller.GetIdentity("invalid", "name", "tag", CancellationToken.None)).Should().BeOfType<BadRequestObjectResult>();
        repository.VerifyAll();
    }

    [Fact]
    public async Task GetByRiotId_ReturnsBadRequestForInvalidRegion()
    {
        var controller = BuildController();

        var result = await controller.GetByRiotId("bad-region", "name", "tag", CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GetByRiotId_WhenStatsServiceFails_PropagatesException()
    {
        var summonerRepository = new Mock<ISummonerRepository>();
        var refreshLockRepository = new Mock<IRefreshLockRepository>();
        var backgroundJobClient = new Mock<IBackgroundJobClient>();
        var statsService = new Mock<ISummonerStatsService>();
        var summoner = new Summoner
        {
            Id = Guid.NewGuid(),
            PlatformRegion = "NA1",
            Region = "americas",
            Puuid = "puuid",
            GameName = "name",
            TagLine = "tag",
            GameNameNormalized = "name",
            TagLineNormalized = "tag",
            SummonerLevel = 200,
            UpdatedAt = DateTime.UtcNow
        };

        summonerRepository
            .Setup(x => x.FindByRiotIdWithRanksAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(summoner);

        statsService
            .Setup(x => x.GetActiveSeasonProfileStatsAsync(summoner.Id, 5, 20, It.IsAny<CancellationToken>(), summoner.PlatformRegion))
            .ThrowsAsync(new SummonerStatsComputationException("Failed to compute active-season profile stats.", new Exception("boom")));

        var controller = BuildController(
            summonerRepository.Object,
            refreshLockRepository.Object,
            backgroundJobClient.Object,
            statsService.Object);

        Func<Task> act = async () => await controller.GetByRiotId("na1", "name", "tag", CancellationToken.None);

        await act.Should().ThrowAsync<SummonerStatsComputationException>();
    }

    [Fact]
    public async Task GetByRiotId_ReturnsTypedMissingStateWhenSummonerMissing()
    {
        var summonerRepository = new Mock<ISummonerRepository>();
        var refreshLockRepository = new Mock<IRefreshLockRepository>();
        var backgroundJobClient = new Mock<IBackgroundJobClient>();
        var statsService = new Mock<ISummonerStatsService>();

        summonerRepository
            .Setup(x => x.FindByRiotIdWithRanksAsync(
                "NA1",
                "name",
                "tag",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Summoner?)null);

        refreshLockRepository.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Data.Models.Service.RefreshLock?)null);

        var controller = BuildController(
            summonerRepository.Object,
            refreshLockRepository.Object,
            backgroundJobClient.Object,
            statsService.Object);
        controller.Url = new StaticUrlHelper("https://localhost/api/summoners/na1/name/tag");

        var result = await controller.GetByRiotId("na1", "name", "tag", CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<SummonerLookupResponse>().Subject;
        payload.Status.Should().Be(SummonerLookupStatuses.Missing);
        payload.Profile.Should().BeNull();
        payload.Message.Should().Contain("Summoner not found");
    }

    [Fact]
    public async Task Analytics_lock_without_operation_returns_retryable_busy_after_rechecking()
    {
        var locks = new Mock<IRefreshLockRepository>();
        locks.Setup(x => x.GetAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new Data.Models.Service.RefreshLock { Key = "analytics", OwnerToken = Guid.NewGuid() });
        var tracker = new Mock<IBackgroundOperationTracker>();
        tracker.Setup(x => x.JoinAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<OperationOwner>(), default))
            .ThrowsAsync(new OperationBusyException());
        var controller = BuildController(refreshLockRepository: locks.Object, tracker: tracker.Object);
        var action = () => controller.RefreshByRiotId("na1", "Name", "Tag", default);
        var failure = await action.Should().ThrowAsync<OperationBusyException>();
        locks.Verify(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), default), Times.Exactly(2));
        var handler = new Transcendence.WebAPI.Errors.ApiExceptionHandler(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Transcendence.WebAPI.Errors.ApiExceptionHandler>.Instance,
            Mock.Of<IProblemDetailsService>());
        await handler.TryHandleAsync(controller.HttpContext, failure.Which, default);
        controller.Response.StatusCode.Should().Be(429);
        controller.Response.Headers.RetryAfter.ToString().Should().Be("5");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_enqueue_releases_each_owned_lease_with_an_independent_token(bool failPriority)
    {
        var locks = new Mock<IRefreshLockRepository>();
        using var cancellation = new CancellationTokenSource();
        var main = Guid.NewGuid();
        var priority = Guid.NewGuid();
        var attempt = 0;
        locks.Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), cancellation.Token))
            .Returns(() =>
            {
                if (++attempt == 1) return Task.FromResult<Guid?>(main);
                cancellation.Cancel();
                return failPriority ? Task.FromCanceled<Guid?>(cancellation.Token) : Task.FromResult<Guid?>(priority);
            });
        locks.Setup(x => x.ReleaseOwnedAsync(It.IsAny<string>(), main, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("release failure"));
        var tracker = new Mock<IBackgroundOperationTracker>();
        tracker.Setup(x => x.CreateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<OperationResource>(),
            It.IsAny<Guid>(), It.IsAny<OperationOwner>(), It.IsAny<OperationDispatch>(), cancellation.Token))
            .ThrowsAsync(new OperationCanceledException());
        var action = () => BuildController(refreshLockRepository: locks.Object, tracker: tracker.Object)
            .RefreshByRiotId("na1", "Name", "Tag", cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();
        locks.Verify(x => x.ReleaseOwnedAsync(It.IsAny<string>(), main,
            It.Is<CancellationToken>(t => !t.IsCancellationRequested)), Times.Once);
        locks.Verify(x => x.ReleaseOwnedAsync(It.IsAny<string>(), priority,
            It.Is<CancellationToken>(t => !t.IsCancellationRequested)), failPriority ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task RefreshByRiotId_WhenLockHeld_ReturnsOwnedOperationWithoutEnqueueing()
    {
        var refreshLockRepository = new Mock<IRefreshLockRepository>();
        var backgroundJobClient = new Mock<IBackgroundJobClient>();
        var lockTelemetry = new Mock<IRefreshLockLifecycleTelemetry>();
        var lockExpiry = DateTime.UtcNow.AddSeconds(45);
        refreshLockRepository
            .Setup(x => x.TryAcquireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        refreshLockRepository
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Data.Models.Service.RefreshLock
            {
                Key = "summoner-refresh:NA1:NAME:TAG",
                LockedUntilUtc = lockExpiry
                , OwnerToken = Guid.NewGuid()
            });

        var controller = BuildController(
            refreshLockRepository: refreshLockRepository.Object,
            backgroundJobClient: backgroundJobClient.Object,
            refreshLockTelemetry: lockTelemetry.Object);
        controller.Url = new StaticUrlHelper("https://localhost/api/summoners/na1/name/tag");

        var result = await controller.RefreshByRiotId("na1", "name", "tag", CancellationToken.None);

        var accepted = result.Should().BeOfType<AcceptedResult>().Subject;
        var payload = accepted.Value.Should().BeOfType<OperationAcceptedResponse>().Subject;
        payload.OperationId.Should().NotBeEmpty();
        payload.StatusUrl.Should().Be($"/api/lol/operations/{payload.OperationId}");
        payload.RetryAfterSeconds.Should().BeGreaterThan(0);
        var expectedKey = RefreshLockKeys.BuildSummonerRefreshKey(Camille.Enums.PlatformRoute.NA1, "name", "tag");
        lockTelemetry.Verify(
            x => x.RecordLifecycleOutcome(expectedKey, "contention", "summoners-controller"),
            Times.Once);
        lockTelemetry.Verify(
            x => x.RecordContentionWaitHint(
                expectedKey,
                It.Is<int>(waitHint => waitHint > 0),
                "summoners-controller"),
            Times.Once);
        backgroundJobClient.Verify(
            x => x.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()),
            Times.Never);
    }

    [Fact]
    public async Task RefreshByRiotId_UsesCanonicalLockKeyNormalizationForContentionChecks()
    {
        var refreshLockRepository = new Mock<IRefreshLockRepository>();
        var observedKeys = new List<string>();
        refreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<string, TimeSpan, CancellationToken>((key, _, _) =>
            {
                observedKeys.Add(key);
                return Task.FromResult<Guid?>(null);
            });
        refreshLockRepository
            .Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Data.Models.Service.RefreshLock
            {
                Key = "summoner-refresh:NA1:NAME:TAG",
                LockedUntilUtc = DateTime.UtcNow.AddSeconds(30)
                , OwnerToken = Guid.NewGuid()
            });

        var controller = BuildController(
            refreshLockRepository: refreshLockRepository.Object,
            backgroundJobClient: Mock.Of<IBackgroundJobClient>());
        controller.Url = new StaticUrlHelper("https://localhost/api/summoners/na1/name/tag");

        await controller.RefreshByRiotId("na1", "  Name  ", "  tag ", CancellationToken.None);

        observedKeys.Should().ContainSingle();
        observedKeys[0].Should()
            .Be(RefreshLockKeys.BuildSummonerRefreshKey(Camille.Enums.PlatformRoute.NA1, "Name", "tag"));
        refreshLockRepository.Verify(
            x => x.GetAsync(observedKeys[0], It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RefreshByRiotId_WhenPriorityLockUnavailable_RecordsMainAcquireAndPriorityContentionTelemetry()
    {
        var expectedMainKey = RefreshLockKeys.BuildSummonerRefreshKey(Camille.Enums.PlatformRoute.NA1, "Name", "Tag");
        var expectedPriorityKey =
            RefreshLockKeys.BuildApiPriorityKey(Camille.Enums.PlatformRoute.NA1, "Name", "Tag");
        var refreshLockRepository = new Mock<IRefreshLockRepository>();
        refreshLockRepository
            .Setup(x => x.TryAcquireOwnedAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<string, TimeSpan, CancellationToken>((key, _, _) =>
                Task.FromResult<Guid?>(key == expectedMainKey ? Guid.NewGuid() : null));
        var backgroundJobClient = new Mock<IBackgroundJobClient>();
        backgroundJobClient
            .Setup(x => x.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()))
            .Returns("job-1");
        var lockTelemetry = new Mock<IRefreshLockLifecycleTelemetry>();

        var controller = BuildController(
            refreshLockRepository: refreshLockRepository.Object,
            backgroundJobClient: backgroundJobClient.Object,
            refreshLockTelemetry: lockTelemetry.Object);
        controller.Url = new StaticUrlHelper("https://localhost/api/summoners/na1/name/tag");

        var result = await controller.RefreshByRiotId("na1", "Name", "Tag", CancellationToken.None);

        var accepted = result.Should().BeOfType<AcceptedResult>().Subject;
        var payload = accepted.Value.Should().BeOfType<OperationAcceptedResponse>().Subject;
        payload.OperationId.Should().NotBeEmpty();
        payload.StatusUrl.Should().Be($"/api/lol/operations/{payload.OperationId}");
        payload.RetryAfterSeconds.Should().Be(2);

        lockTelemetry.Verify(
            x => x.RecordLifecycleOutcome(expectedMainKey, "acquired", "summoners-controller"),
            Times.Once);
        lockTelemetry.Verify(
            x => x.RecordLifecycleOutcome(expectedPriorityKey, "contention", "summoners-controller"),
            Times.Once);
        lockTelemetry.Verify(
            x => x.RecordContentionWaitHint(expectedPriorityKey, 900, "summoners-controller"),
            Times.Once);
        backgroundJobClient.Verify(
            x => x.Create(It.IsAny<Hangfire.Common.Job>(), It.IsAny<Hangfire.States.IState>()),
            Times.Once);
    }

    private SummonersController BuildController(
        ISummonerRepository? summonerRepository = null,
        IRefreshLockRepository? refreshLockRepository = null,
        IBackgroundJobClient? backgroundJobClient = null,
        ISummonerStatsService? statsService = null,
        IMultiSearchService? multiSearchService = null,
        IRefreshLockLifecycleTelemetry? refreshLockTelemetry = null,
        IBackgroundOperationTracker? tracker = null)
    {
        var effectiveSummonerRepository = summonerRepository ?? Mock.Of<ISummonerRepository>();
        var effectiveRefreshLockRepository = refreshLockRepository ?? Mock.Of<IRefreshLockRepository>();
        var effectiveBackgroundJobClient = backgroundJobClient ?? Mock.Of<IBackgroundJobClient>();
        return new SummonersController(
            new SummonerProfileService(
                effectiveSummonerRepository,
                statsService ?? Mock.Of<ISummonerStatsService>(),
                Mock.Of<ISummonerMatchHistoryService>(),
                cacheProvider.GetRequiredService<HybridCache>()),
            new SummonerRefreshCoordinator(
                effectiveRefreshLockRepository,
                tracker ?? NewTracker(),
                NewDispatcher(effectiveBackgroundJobClient),
                refreshLockTelemetry ?? Mock.Of<IRefreshLockLifecycleTelemetry>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SummonerRefreshCoordinator>.Instance),
            multiSearchService ?? Mock.Of<IMultiSearchService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = BuildUser()
                }
            }
        };
    }

    private static ClaimsPrincipal BuildUser()
    {
        return new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())],
            "unit-test"));
    }

    private static IBackgroundOperationTracker NewTracker()
    {
        var tracker = new Mock<IBackgroundOperationTracker>();
        tracker.Setup(x => x.CreateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<OperationResource>(),
            It.IsAny<Guid>(), It.IsAny<OperationOwner>(), It.IsAny<OperationDispatch>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackedOperation(Guid.NewGuid(), Guid.NewGuid()));
        tracker.Setup(x => x.JoinAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<OperationOwner>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new TrackedOperation(Guid.NewGuid(), Guid.NewGuid()));
        return tracker.Object;
    }
    private static IBackgroundOperationDispatcher NewDispatcher(IBackgroundJobClient jobs)
    {
        var dispatcher = new Mock<IBackgroundOperationDispatcher>();
        dispatcher.Setup(x => x.DispatchAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, CancellationToken>((_, _) =>
            {
                jobs.Create(Hangfire.Common.Job.FromExpression(() => Console.WriteLine("tracked-test")), new Hangfire.States.EnqueuedState());
                return Task.CompletedTask;
            });
        return dispatcher.Object;
    }

    private sealed class StaticUrlHelper(string url) : IUrlHelper
    {
        private static readonly ActionContext StaticActionContext =
            new(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());

        public ActionContext ActionContext => StaticActionContext;

        public string? Action(UrlActionContext actionContext)
        {
            return url;
        }

        public string? Content(string? contentPath)
        {
            return contentPath;
        }

        public bool IsLocalUrl(string? urlToTest)
        {
            return true;
        }

        public string? Link(string? routeName, object? values)
        {
            return url;
        }

        public string? RouteUrl(UrlRouteContext routeContext)
        {
            return url;
        }
    }
}
