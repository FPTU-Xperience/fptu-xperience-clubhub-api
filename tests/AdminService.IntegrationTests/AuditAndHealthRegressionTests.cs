using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Contracts;
using AdminService.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AdminService.IntegrationTests;

public sealed class AuditAndHealthRegressionTests
{
    [Fact]
    public async Task AuditSearch_RejectsLongInputAndTreatsEmojiAsARealFilter()
    {
        await using var factory = new AdminApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin");
        const string endpoint = "/api/v1/admin/audit-events?search=";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(endpoint + new string('x', 500))).StatusCode);
        var matches = await client.GetFromJsonAsync<JsonElement>(endpoint + Uri.EscapeDataString("🧪"));
        Assert.Equal(0, matches.GetProperty("pagination").GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task AuditEvents_WithNumericBooleanAndNullMetadata_Returns200AndStringifiedMetadata()
    {
        await using var factory = new AdminApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            db.AuditRecords.Add(new AuditRecord
            {
                Id = Guid.NewGuid(),
                ActorSubjectId = "202",
                ActorEmail = "ctsv@fpt.edu.vn",
                ActorRolesJson = "[\"STUDENT_AFFAIRS_ADMIN\"]",
                Action = "DECLARATION_APPROVED",
                ResourceType = "SelfDeclaration",
                ResourceId = "regression-club-1062",
                CorrelationId = "corr-audit-regression-001",
                TimestampUtc = DateTimeOffset.UtcNow,
                Outcome = "SUCCESS",
                MetadataJson = "{\"clubId\":1062,\"isApproved\":true,\"note\":null,\"tags\":[\"A\",\"B\"]}"
            });
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync("/api/v1/admin/audit-events?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var items = payload.GetProperty("items").EnumerateArray().ToArray();
        var item = Assert.Single(items, x => x.GetProperty("resourceId").GetString() == "regression-club-1062");

        Assert.Equal("STUDENT_AFFAIRS_ADMIN", item.GetProperty("actorRoles")[0].GetString());
        var metadata = item.GetProperty("metadata");
        Assert.Equal("1062", metadata.GetProperty("clubId").GetString());
        Assert.Equal("true", metadata.GetProperty("isApproved").GetString());
        Assert.Equal(JsonValueKind.Null, metadata.GetProperty("note").ValueKind);
        Assert.Equal("[\"A\",\"B\"]", metadata.GetProperty("tags").GetString());
    }

    [Fact]
    public async Task HealthStats_UsesRemoteAuthAndClubCounts_WhenUpstreamServicesRespond()
    {
        string? observedAuthHeaderForUsers = null;
        string? observedAuthHeaderForClubs = null;

        await using var baseFactory = new AdminApiFactory();
        using var configuredFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("RecommendationAuth", client => client.BaseAddress = new Uri("http://auth-test.invalid/"))
                    .ConfigurePrimaryHttpMessageHandler(() => new StubResponseHandler(request =>
                    {
                        observedAuthHeaderForUsers = request.Headers.Authorization?.ToString();
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = JsonContent.Create(new { totalUsers = 42, activeUsers = 39 })
                        };
                    }));

                services.AddHttpClient("ExperienceClub", client => client.BaseAddress = new Uri("http://club-test.invalid/"))
                    .ConfigurePrimaryHttpMessageHandler(() => new StubResponseHandler(request =>
                    {
                        observedAuthHeaderForClubs = request.Headers.Authorization?.ToString();
                        var clubs = Enumerable.Range(1, 8).Select(i => new { id = i }).ToArray();
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = JsonContent.Create(clubs)
                        };
                    }));
            });
        });

        using var client = configuredFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin");

        var response = await client.GetAsync("/api/v1/admin/health/stats");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stats = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(42, stats.GetProperty("accounts").GetInt32());
        Assert.Equal(8, stats.GetProperty("clubs").GetInt32());
        Assert.Equal("Bearer admin", observedAuthHeaderForUsers);
        Assert.Equal("Bearer admin", observedAuthHeaderForClubs);
    }

    [Fact]
    public void BenchmarkConfigResponse_EqualDefaultTaus_SumsToExact100Percent()
    {
        var entity = new SemesterBenchmarkConfig
        {
            SemesterCode = "FALL2026",
            AcademicYear = "2026-2027",
            TauAcademic = 1000m,
            TauResearch = 1000m,
            TauGlobal = 1000m,
            TauCultureSports = 1000m,
            TauCommunity = 1000m,
            TauEntrepreneurship = 1000m
        };

        var dto = BenchmarkConfigResponse.From(entity);

        Assert.NotNull(dto.Capabilities);
        Assert.Equal(6, dto.Capabilities.Count);
        Assert.Equal(100.0m, dto.Capabilities.Sum(c => c.Weight));
    }

    [Fact]
    public void BenchmarkConfigResponse_ApprovedStatus_MarksIsLockedTrueAndStatusLocked()
    {
        var entity = new SemesterBenchmarkConfig
        {
            SemesterCode = "FALL2026",
            AcademicYear = "2026-2027",
            IsActive = true,
            IsLocked = false,
            ApprovalStatus = "APPROVED"
        };

        var dto = BenchmarkConfigResponse.From(entity);

        Assert.True(dto.IsLocked);
        Assert.Equal("LOCKED", dto.Status);
    }

    private sealed class StubResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
