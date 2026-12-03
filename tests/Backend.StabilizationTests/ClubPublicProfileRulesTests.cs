using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubService.Data;
using ClubService.Mappers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
namespace Backend.StabilizationTests;
public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task ClubPublicRulesAndJoiningInformationRoundTripWithoutChangingPrivateMemberships()
    {
        await using var app = await CreateClubManagerAppAsync();
        using var client = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        await using var scope = app.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var club = (await db.Clubs.AsNoTracking().SingleAsync(x => x.Id == 1));
        var response = await client.PatchAsJsonAsync("/api/clubs/1/public-profile", new
        {
            expectedVersion = club.ConcurrencyToken,
            tagline = " Build together ",
            membershipRequirements = "Students interested in software.\nNo prior experience required.",
            rules = "1. Respect members.\n2. Notify the team before missing a session.",
            websiteUrl = "https://example.test/club",
            socialUrl = "https://social.example.test/club",
            expectedLocation = "Room A"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Build together", body.GetProperty("tagline").GetString()); Assert.Contains("Respect members", body.GetProperty("rules").GetString());
        Assert.Equal("Room A", body.GetProperty("locationLabel").GetString()); Assert.False(body.TryGetProperty("members", out _));
        var saved = await db.Clubs.AsNoTracking().SingleAsync(x => x.Id == 1); Assert.Equal("https://example.test/club", saved.WebsiteUrl);
        Assert.Equal(saved.Rules, ClubMappers.ToResponse(saved).Rules);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync("/api/clubs/1/public-profile", new { expectedVersion = club.ConcurrencyToken, rules = "Stale update" })).StatusCode);
        var cleared = await client.PatchAsJsonAsync("/api/clubs/1/public-profile", new { expectedVersion = saved.ConcurrencyToken, websiteUrl = "", socialUrl = "", rules = "" });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode); Assert.Equal("", (await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rules").GetString());
    }
    [Theory]
    [InlineData("websiteUrl", "javascript:alert(1)")]
    [InlineData("socialUrl", "http://example.test")]
    [InlineData("websiteUrl", "https://user:password@example.test")]
    public async Task ClubPublicLinksRejectUnsafeDestinations(string field, string value)
    {
        await using var app = await CreateClubManagerAppAsync(); using var client = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        await using var scope = app.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
        var club = await db.Clubs.AsNoTracking().SingleAsync(x => x.Id == 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync("/api/clubs/1/public-profile", new Dictionary<string, object> { ["expectedVersion"] = club.ConcurrencyToken, [field] = value })).StatusCode);
        Assert.Equal("", (await db.Clubs.AsNoTracking().SingleAsync(x => x.Id == 1)).WebsiteUrl);
    }
    [Fact]
    public async Task ClubRulesAreBoundedAndCannotBeChangedByUnrelatedManagers()
    {
        await using var app = await CreateClubManagerAppAsync(); using var owner = CreateAdminContractClient(app, 100, AuthRoles.ClubManager); using var other = CreateAdminContractClient(app, 101, AuthRoles.ClubManager);
        await using var scope = app.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>(); var club = await db.Clubs.AsNoTracking().SingleAsync(x => x.Id == 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PatchAsJsonAsync("/api/clubs/1/public-profile", new { expectedVersion = club.ConcurrencyToken, rules = "Forged" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync("/api/clubs/1/public-profile", new { expectedVersion = club.ConcurrencyToken, rules = new string('x', 12001) })).StatusCode);
    }
}
