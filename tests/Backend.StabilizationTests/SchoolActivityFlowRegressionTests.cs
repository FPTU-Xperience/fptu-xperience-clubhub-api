using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Contracts;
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
            db.Sessions.Add(new ActivitySession { ActivityId = activity.Id, SemesterId = activity.SemesterId!,
                StartTimeUtc = DateTimeOffset.UtcNow.AddHours(-2), EndTimeUtc = DateTimeOffset.UtcNow.AddHours(-1) });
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
    public async Task CampusAttendanceQrUsesConfiguredSessionAndEnforcesRoleCampusAndGeofence()
    {
        await using var app = await CreateManagerSessionAppAsync(outside: true);
        var clock = (ManagerClock)app.Services.GetRequiredService<TimeProvider>();
        Guid version;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            var activity = await db.Activities.SingleAsync();
            activity.ClubId = 0;
            activity.OrganizerCampusCode = "HN";
            activity.ScoringSnapshotJson = JsonSerializer.Serialize(ManagerSource() with { ClubId = 0 }, ExperienceJson);
            var existing = await db.Sessions.SingleAsync();
            existing.ScoringSnapshotJson = "";
            await db.SaveChangesAsync();
            version = activity.Version;
        }

        using var organizer = CreateAdminContractClient(app, 102, AuthRoles.StudentAffairsAdmin);
        using var otherCampus = CreateAdminContractClient(app, 106, AuthRoles.StudentAffairsAdmin);
        using var student = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var operations = await organizer.GetFromJsonAsync<JsonElement>("/api/activities/campus/1/operations");
        Assert.True(operations.GetProperty("canConfigureQr").GetBoolean());
        var opensAt = clock.Current.AddMinutes(10);
        var closesAt = opensAt.AddMinutes(30);
        var policy = new AttendancePolicyRequest("ONSITE", opensAt, closesAt, new(10, 106, 100), true);
        organizer.DefaultRequestHeaders.Add("Idempotency-Key", "campus-on-site-session");
        var created = await organizer.PostAsJsonAsync("/api/activities/campus/1/sessions", new
        {
            expectedVersion = version, startTimeUtc = opensAt, endTimeUtc = closesAt,
            opensAt, closesAt, location = "Test campus", attendancePolicy = policy
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var challengePath = $"/api/activities/1/sessions/{sessionId}/personal-attendance-code";
        var location = new PersonalAttendanceCodeRequest(new(10, 106, 10));
        Assert.Equal(HttpStatusCode.Conflict, (await student.PostAsJsonAsync(challengePath, location)).StatusCode);
        clock.Current = opensAt.AddSeconds(1);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync(challengePath, new PersonalAttendanceCodeRequest())).StatusCode);
        var issued = await student.PostAsJsonAsync(challengePath, location);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var code = await issued.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(sessionId, code.GetProperty("sessionId").GetInt32());

        var challenge = code.GetProperty("challenge").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await otherCampus.PostAsJsonAsync("/api/activities/1/resolve-attendance-code", new { code = challenge })).StatusCode);
        organizer.DefaultRequestHeaders.Remove("Idempotency-Key");
        organizer.DefaultRequestHeaders.Add("Idempotency-Key", "campus-personal-qr");
        var accepted = await organizer.PostAsJsonAsync("/api/activities/1/check-in", new { sessionId, challenge });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("VERIFIED", (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClubAttendanceQrUsesTheSameScannerContractForOpenAndInternalActivities(bool openToCampus)
    {
        await using var app = await CreateManagerSessionAppAsync(outside: openToCampus);
        using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var student = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var issued = await student.PostAsJsonAsync("/api/activities/1/sessions/1/personal-attendance-code",
            new PersonalAttendanceCodeRequest(new(10, 106, 10)));
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var code = await issued.Content.ReadFromJsonAsync<JsonElement>();
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "club-qr-check-in");
        var accepted = await manager.PostAsJsonAsync("/api/activities/1/check-in", new
        {
            sessionId = 1, challenge = code.GetProperty("challenge").GetString()
        });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("VERIFIED", (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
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
