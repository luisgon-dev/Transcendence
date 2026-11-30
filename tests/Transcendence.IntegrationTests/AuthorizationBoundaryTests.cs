using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;
using Transcendence.Data;
using Transcendence.Data.Models.Auth;
using Transcendence.Service.Core.Services.Auth.Interfaces;
using Transcendence.Service.Core.Services.Auth.Models;

namespace Transcendence.IntegrationTests;

/// <summary>
/// Exercises the real access-control boundary end-to-end through the actual middleware pipeline
/// (authentication schemes + authorization policies), which the unit tests bypass with hand-built
/// principals. For each protection tier we assert: no credentials → 401, wrong credentials →
/// 401/403, correct credentials → the request is authorized (never 401/403).
///
/// Credentials are minted through the app's own machinery so the tests fail if that machinery breaks:
/// a real DB-backed API key (hashed lookup path) and real <see cref="IJwtService"/> tokens signed with
/// the host's own key.
/// </summary>
[Collection(PostgresIntegrationCollection.Name)]
public sealed class AuthorizationBoundaryTests(PostgresIntegrationFixture fixture)
{
    [Fact]
    public void Competitive_intelligence_openapi_serializes_named_operations_and_actual_security_schemes()
    {
        var document = fixture.Factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        using var output = new StringWriter();
        document.SerializeAsV3(new OpenApiJsonWriter(output));
        using var serialized = JsonDocument.Parse(output.ToString());
        var paths = serialized.RootElement.GetProperty("paths");
        var analysis = paths.GetProperty("/api/lol/draft/analyze").GetProperty("post");
        analysis.GetProperty("operationId").GetString().Should().Be("AnalyzeDraft");
        analysis.GetProperty("security").EnumerateArray().SelectMany(x => x.EnumerateObject().Select(p => p.Name))
            .Should().BeEquivalentTo("ApiKey", "Bearer");
        var goals = paths.GetProperty("/api/lol/summoners/{summonerId}/coaching/goals").GetProperty("post");
        goals.GetProperty("operationId").GetString().Should().Be("SaveCoachingGoal");
        goals.GetProperty("security").EnumerateArray().SelectMany(x => x.EnumerateObject().Select(p => p.Name))
            .Should().Equal("Bearer");
        var research = paths.GetProperty("/api/lol/analytics/history/{championId}").GetProperty("get");
        research.GetProperty("operationId").GetString().Should().Be("GetHistoricalChampionResearch");
        (research.TryGetProperty("security", out var requirements) && requirements.GetArrayLength() > 0).Should().BeFalse();
    }

    private const string PublicEndpoint = "/api/lol/analytics/regions";
    private const string AppOnlyEndpoint = "/api/lol/summoners/multi-search";               // POST
    private const string UserOnlyEndpoint = "/api/users/me/favorites";                       // GET
    private const string AdminOnlyEndpoint = "/api/admin/pro-summoners";                     // GET

    [Fact]
    public async Task Release_identity_requires_admin_and_reports_applied_schema()
    {
        var client = fixture.Factory.CreateClient();
        (await client.GetAsync("/api/admin/release")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = Bearer(MintToken());
        (await client.GetAsync("/api/admin/release")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Authorization = Bearer(MintToken("admin"));
        var response = await client.GetAsync("/api/admin/release");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var release = await response.Content.ReadFromJsonAsync<Transcendence.Service.Core.Services.Admin.Models.AdminReleaseResponse>();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TranscendenceContext>();
        var applied = await db.Database.GetAppliedMigrationsAsync();
        release!.LatestAppliedMigration.Should().Be(applied.Last());
        release.SourceRevision.Should().NotBeNullOrWhiteSpace();
    }

    // ---- public ----

    [Fact]
    public async Task Public_Endpoint_IsReachable_WithoutCredentials()
    {
        var response = await fixture.Factory.CreateClient().GetAsync(PublicEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- AppOnly (X-API-Key) ----

    [Fact]
    public async Task AppOnly_WithoutApiKey_Is401()
    {
        var response = await PostAppOnlyRequestAsync(fixture.Factory.CreateClient());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AppOnly_WithInvalidApiKey_Is401()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", "trn_not_a_real_key");
        var response = await PostAppOnlyRequestAsync(client);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AppOnly_WithValidApiKey_IsAuthorized()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", await CreateApiKeyAsync());
        var response = await PostAppOnlyRequestAsync(client);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- UserOnly (JWT) ----

    [Fact]
    public async Task UserOnly_WithoutJwt_Is401()
    {
        var response = await fixture.Factory.CreateClient().GetAsync(UserOnlyEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task UserOnly_WithValidUserJwt_IsAuthorized()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(MintToken());
        var response = await client.GetAsync(UserOnlyEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- AdminOnly (JWT + admin role) ----

    [Fact]
    public async Task AdminOnly_WithoutJwt_Is401()
    {
        var response = await fixture.Factory.CreateClient().GetAsync(AdminOnlyEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AdminOnly_WithNonAdminUserJwt_Is403()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(MintToken());
        var response = await client.GetAsync(AdminOnlyEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AdminOnly_WithAdminJwt_IsAuthorized()
    {
        var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(MintToken(SystemRoles.Admin));
        var response = await client.GetAsync(AdminOnlyEndpoint);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- credential minting through the app's own services ----

    private static Task<HttpResponseMessage> PostAppOnlyRequestAsync(HttpClient client) =>
        client.PostAsJsonAsync(AppOnlyEndpoint, new { region = "NA1", summoners = Array.Empty<object>() });

    private async Task<string> CreateApiKeyAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var apiKeys = scope.ServiceProvider.GetRequiredService<IApiKeyService>();
        var created = await apiKeys.CreateAsync(new ApiKeyCreateRequest("integration-test"), CancellationToken.None);
        return created.PlaintextKey;
    }

    private string MintToken(params string[] roles)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var jwt = scope.ServiceProvider.GetRequiredService<IJwtService>();
        return jwt.GenerateAccessToken(new UserAccount
        {
            Id = Guid.NewGuid(),
            Email = "integration@test.local",
            EmailNormalized = "INTEGRATION@TEST.LOCAL",
            Roles = roles.Select(role => new UserRole { Role = role }).ToList()
        });
    }

    private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);
}
