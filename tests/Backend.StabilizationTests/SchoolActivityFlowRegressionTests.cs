using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using AdminService.Contracts;
using AdminService.Data;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Theory]
    [InlineData("HN", true, "PUBLISHED", HttpStatusCode.OK)]
    [InlineData("HN", true, "COMPLETED", HttpStatusCode.OK)]
    [InlineData("HCM", true, "PUBLISHED", HttpStatusCode.NotFound)]
    [InlineData("HN", false, "PUBLISHED", HttpStatusCode.Forbidden)]
    public async Task SchoolSessionProjectionUsesCampusAuthorityWithoutRequiringClubZeroMembership(
        string campus, bool registered, string publication, HttpStatusCode expected)
    {
        await using var app = await CreateSessionSourceAppAsync(registered: registered, campus: campus, publication: publication);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            var activity = await db.Activities.SingleAsync();
            activity.ClubId = 0; activity.OrganizerCampusCode = "HN"; activity.IsInternal = false;
            foreach (var session in await db.Sessions.ToListAsync())
            {
                var source = JsonSerializer.Deserialize<ExperienceSourceSnapshot>(session.ScoringSnapshotJson!, ExperienceJson)!;
                session.ScoringSnapshotJson = JsonSerializer.Serialize(source with { ClubId = 0 }, ExperienceJson);
            }
            await db.SaveChangesAsync();
        }
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var response = await client.GetAsync("/api/v2/activities/1/sessions");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(3, body.GetProperty("totalItems").GetInt32());
            Assert.DoesNotContain("PRIVATE_OTHER_STUDENT", body.GetRawText());
        }
    }

    [Fact]
    public async Task SchoolQuestIsRecommendedAndJoinableUsingExplicitCampusActivityCandidates()
    {
        var state = new StudentSourceState();
        state.Activities = [state.Activities[0] with { ClubId = 0, ClubCode = "", ClubName = "Student Affairs" }];
        var reads = 0;
        state.CandidateObserver = query => { Assert.True(query.IncludeCampusActivities); reads++; };
        await using var app = await CreateStudentAdminAppAsync(state);
        Guid questId;
        await using (var scope = app.Services.CreateAsyncScope())
            questId = await SeedStudentConfiguredQuestAsync(scope.ServiceProvider.GetRequiredService<AdminDbContext>());
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/v1/quests?semester=FA26&page=1");
        Assert.Equal(questId.ToString(), Assert.Single(catalog.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/v1/quests/{questId}/join", new JoinQuestRequest(null))).StatusCode);
        Assert.True(reads >= 2);
    }

    [Fact]
    public async Task SchoolQuestCatalogCannotBypassCanonicalCampusByDisablingRecommendations()
    {
        await using var app = await CreateStudentAdminAppAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            var id = await SeedStudentConfiguredQuestAsync(db);
            var original = await db.Quests.SingleAsync(x => x.Id == id);
            db.Quests.Add(new Quest
            {
                Title = "Foreign campus task",
                SemesterCode = "FA26",
                CampusCode = "HCM",
                CriteriaVersion = Guid.NewGuid(),
                CriteriaSnapshotJson = original.CriteriaSnapshotJson
            });
            await db.SaveChangesAsync();
        }
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var body = await client.GetFromJsonAsync<JsonElement>("/api/v1/quests?recommended=false&page=1");
        Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain("Foreign campus task", body.GetRawText());
    }
}
