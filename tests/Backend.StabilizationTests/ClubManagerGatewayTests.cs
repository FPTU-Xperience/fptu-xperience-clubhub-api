using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    private static IEnumerable<string> NamedGatewayTestPolicies(IConfiguration configuration)
        => configuration.GetSection("ReverseProxy:Routes").GetChildren()
            .Select(route => route["RateLimiterPolicy"]).OfType<string>()
            .Where(policy => !string.Equals(policy, "disable", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(policy, "default", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task ProfileReads_RequireSignInAndRemainAvailableWhenWriteLimitIsReached()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        const string routeConfig = "src/Gateway/ApiGateway/yarp.json";
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, routeConfig))) folder = folder.Parent;
        Assert.NotNull(folder);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddJsonFile(Path.Combine(folder!.FullName, routeConfig));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub", ["Jwt:Audience"] = "ClubReportHub.Client", ["Jwt:SigningKey"] = SigningKey
        });
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetFixedWindowLimiter("one-request", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 1, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                }));
            foreach (var policy in NamedGatewayTestPolicies(builder.Configuration))
                options.AddPolicy(policy, _ => RateLimitPartition.GetNoLimiter("test-global-limit"));
        });
        builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapReverseProxy(proxy => proxy.Use(async (HttpContext http, RequestDelegate _) =>
            await http.Response.WriteAsJsonAsync(http.GetReverseProxyFeature().Route.Config.ClusterId)));
        await app.StartAsync();
        using var anonymous = app.GetTestClient();
        using var member = CreateAdminContractClient(app, 100, AuthRoles.ClubMember);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/users/me/profile")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.PatchAsync("/api/users/me/profile", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await member.PatchAsync("/api/users/me/profile", null)).StatusCode);

        var profileReads = new Dictionary<string, string>
        {
            ["/api/users/me/profile"] = "auth-service",
            ["/api/users/101/profile-summary"] = "auth-service",
            ["/api/clubs/me/memberships"] = "club-service",
            ["/api/clubs/1/members/101"] = "club-service",
            ["/api/v1/declarations/me/radar"] = "admin-service",
            ["/api/users/me/activity-history"] = "activity-service"
        };
        foreach (var (path, cluster) in profileReads)
        {
            using var response = await member.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(cluster, await response.Content.ReadFromJsonAsync<string>());
        }
    }

    [Theory]
    [InlineData("GET", "/api/academic-calendar/2026/FA", "admin-service")]
    [InlineData("PUT", "/api/academic-calendar/2026/FA", "admin-service")]
    [InlineData("GET", "/api/users/me/study-schedule/2026/FA/3W", "auth-service")]
    [InlineData("PUT", "/api/users/me/study-schedule/2026/FA/3W/1/mon/slot-1", "auth-service")]
    [InlineData("DELETE", "/api/users/me/study-schedule/2026/FA/3W/1/mon/slot-1", "auth-service")]
    [InlineData("POST", "/api/users/me/study-schedule/2026/FA/3W/bulk-import", "auth-service")]
    [InlineData("GET", "/api/clubs/1/eligible-members", "club-service")]
    [InlineData("POST", "/api/v1/semesters/FALL2026/roster-imports/preview", "admin-service")]
    [InlineData("POST", "/api/v1/semesters/FALL2026/roster-imports/11111111-1111-1111-1111-111111111111/commit", "admin-service")]
    [InlineData("POST", "/api/activity-applications", "activity-service")]
    [InlineData("GET", "/api/activity-applications/1", "activity-service")]
    [InlineData("POST", "/api/activity-applications/1/review", "activity-service")]
    [InlineData("GET", "/api/clubs/1/activity-recruitments", "activity-service")]
    [InlineData("GET", "/api/activities/1/staffing", "activity-service")]
    [InlineData("PATCH", "/api/activities/1/publication", "activity-service")]
    [InlineData("POST", "/api/activities/1/recruitment/positions/11111111-1111-1111-1111-111111111111/join", "activity-service")]
    [InlineData("POST", "/api/media/upload-intents", "auth-service")]
    [InlineData("GET", "/api/contributions/11111111-1111-1111-1111-111111111111", "admin-service")]
    [InlineData("POST", "/api/activities/1/contributions", "admin-service")]
    [InlineData("POST", "/api/activities/1/sessions/1/manual-attendance-requests", "admin-service")]
    [InlineData("POST", "/api/activities/1/sessions/1/manual-attendance-requests/11111111-1111-1111-1111-111111111111/review", "admin-service")]
    [InlineData("GET", "/api/users/me/contributions", "admin-service")]
    [InlineData("GET", "/api/users/me/experience-ledger", "admin-service")]
    [InlineData("GET", "/api/verifications/me/queue", "admin-service")]
    [InlineData("POST", "/api/verification-assignments", "admin-service")]
    [InlineData("GET", "/api/clubs/1/experience-statistics", "admin-service")]
    [InlineData("POST", "/api/clubs/1/experience-reports", "export-service")]
    [InlineData("GET", "/api/clubs/1/experience-reports/11111111-1111-1111-1111-111111111111/download", "export-service")]
    [InlineData("GET", "/api/club-experience-reports/11111111-1111-1111-1111-111111111111", "export-service")]
    [InlineData("POST", "/api/activities/1/sessions", "activity-service")]
    [InlineData("PATCH", "/api/clubs/1/public-profile", "club-service")]
    [InlineData("PUT", "/api/clubs/1/semester-plans/FALL2026", "club-service")]
    public async Task ClubManager_GatewayRoutesNewApisToOwningServiceBeforeLegacyCatchAll(string method, string path, string expectedCluster)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "src", "Gateway", "ApiGateway", "yarp.json"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Configuration.AddJsonFile(Path.Combine(folder!.FullName, "src", "Gateway", "ApiGateway", "yarp.json"));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Issuer"] = "ClubReportHub", ["Jwt:Audience"] = "ClubReportHub.Client", ["Jwt:SigningKey"] = SigningKey });
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddRateLimiter(options =>
        {
            foreach (var policy in NamedGatewayTestPolicies(builder.Configuration))
                options.AddPolicy(policy, _ => RateLimitPartition.GetNoLimiter("test-route-selection"));
        });
        builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter();
        // Exercise ASP.NET/YARP route selection, replacing only the remote transport.
        app.MapReverseProxy(proxy => proxy.Use(async (HttpContext http, RequestDelegate _) => await http.Response.WriteAsJsonAsync(new
        {
            cluster = http.GetReverseProxyFeature().Route.Config.ClusterId
        })));
        await app.StartAsync(); using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        var response = await manager.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedCluster, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cluster").GetString());
    }
}
