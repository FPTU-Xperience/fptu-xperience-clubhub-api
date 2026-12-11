using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Infrastructure;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task ActivityReminderPreferenceIsStoredOnlyForTheAuthenticatedAccount()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey
        });
        var dbName = $"activity-reminder-preferences-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<ActivityDbContext>(options => options.UseInMemoryDatabase(dbName));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(Substitute.For<IEventBus>());
        builder.Services.AddSingleton(CreateClubAccessClient());
        builder.Services.AddSingleton(new ReportVerificationClient(
            CreateFakeHttpClient(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            NullLogger<ReportVerificationClient>.Instance));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapActivityEndpoints();

        await app.StartAsync();
        const string path = "/api/activities/me/reminder-preference";
        using var client = app.GetTestClient();
        using var unauthorized = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(104, AuthRoles.ClubMember));
        Assert.Equal(30, (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("leadMinutes").GetInt32());
        using var invalid = await client.PutAsJsonAsync(path, new { leadMinutes = 45 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var saved = await client.PutAsJsonAsync(path, new { leadMinutes = 15 });
        saved.EnsureSuccessStatusCode();
        Assert.Equal(15, (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("leadMinutes").GetInt32());

        using var anotherAccount = app.GetTestClient();
        anotherAccount.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(105, AuthRoles.ClubMember));
        Assert.Equal(30, (await anotherAccount.GetFromJsonAsync<JsonElement>(path)).GetProperty("leadMinutes").GetInt32());
        Assert.Equal(15, (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("leadMinutes").GetInt32());

        using var updated = await client.PutAsJsonAsync(path, new { leadMinutes = 30 });
        updated.EnsureSuccessStatusCode();
        Assert.Equal(30, (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("leadMinutes").GetInt32());
    }
}
