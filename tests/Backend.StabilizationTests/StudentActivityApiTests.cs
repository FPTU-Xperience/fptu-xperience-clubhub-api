using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task TaggedCampusActivitiesEnterRecommendationSourceOnlyForMatchingCampus()
    {
        await using var app = await CreateStudentActivityAppAsync(studentCampusCode: CampusCodes.Hanoi);
        int activityId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            var same = StudentActivity("Same campus");
            same.ClubId = 0;
            same.OrganizerCampusCode = CampusCodes.Hanoi;
            same.TagSelectionJson = DiscoveryTags.Store(new(["RealWorldWork"], "workshop", ["API design"]));
            var other = StudentActivity("Other campus");
            other.ClubId = 0;
            other.OrganizerCampusCode = CampusCodes.HoChiMinh;
            db.AddRange(same, other);
            await db.SaveChangesAsync();
            activityId = same.Id;
        }
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", TestInternalWorkflowToken);
        async Task<StudentActivityPage> Candidates(bool includeCampus)
        {
            using var response = await client.PostAsJsonAsync("/api/internal/experience/student/candidates",
                new StudentCandidateQuery(104) { IncludeCampusActivities = includeCampus });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<StudentActivityPage>())!;
        }
        Assert.Empty((await Candidates(false)).Items);
        var activity = Assert.Single((await Candidates(true)).Items);
        Assert.Equal(activityId, activity.Id);
        Assert.Equal(CampusCodes.Hanoi, activity.RecommendationSource?.OrganizerCampusCode);
        Assert.Contains(activity.DiscoveryTags, tag => tag.Id == "experience:RealWorldWork");
    }

    [Fact]
    public async Task Student_DiscoveryPagesOnlyVisiblePublishedActivitiesAndNeverReturnsRoster()
    {
        await using var app = await CreateStudentActivityAppAsync();
        int hidden;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            db.Activities.AddRange(Enumerable.Range(1, 55).Select(i => StudentActivity("Public " + i)));
            var privateActivity = StudentActivity("Private"); privateActivity.IsInternal = true; privateActivity.DiscoveryVisibility = "CLUB_ONLY"; db.Activities.Add(privateActivity);
            var draft = StudentActivity("Draft"); draft.PublicationStatus = "DRAFT"; db.Activities.Add(draft);
            var cancelled = StudentActivity("Cancelled"); cancelled.Status = ActivityStatuses.Cancelled; db.Activities.Add(cancelled);
            var ended = StudentActivity("Ended"); ended.EndTimeUtc = DateTimeOffset.UtcNow.AddDays(-1); ended.StartTimeUtc = ended.EndTimeUtc.AddHours(-1); db.Activities.Add(ended);
            var otherCampus = StudentActivity("Other campus"); otherCampus.ClubId = 2; db.Activities.Add(otherCampus);
            await db.SaveChangesAsync(); hidden = privateActivity.Id;
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = 1, UserId = 105, FullName = "PRIVATE STUDENT NAME" });
            await db.SaveChangesAsync();
        }
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var page = await client.GetFromJsonAsync<JsonElement>("/api/v2/activities/feed?page=1&pageSize=50");
        Assert.Equal(55, page.GetProperty("totalItems").GetInt32());
        Assert.Equal(50, page.GetProperty("items").GetArrayLength());
        var second = await client.GetFromJsonAsync<JsonElement>("/api/v2/activities/feed?page=2&pageSize=50");
        Assert.Equal(5, second.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain("PRIVATE STUDENT", page.GetRawText());
        Assert.DoesNotContain("participants", page.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", page.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v2/activities/{hidden}")).StatusCode);
        var visible = page.GetProperty("items")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v2/activities/{visible}")).StatusCode);
        using var anonymous = app.GetTestClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v2/activities/feed")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.PostAsJsonAsync("/api/internal/experience/student/candidates", new StudentCandidateQuery(104))).StatusCode);
    }

    [Fact]
    public async Task Student_RecruitmentDirectoryOnlyListsVisibleOpenVacancies()
    {
        await using var app = await CreateStudentActivityAppAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            async Task Add(string title, int clubId = 1, string status = "OPEN", string visibility = "PUBLIC",
                string eligibility = "SCHOOL_STUDENTS", bool published = true, bool archived = false,
                bool filled = false, bool actionFull = false, string semester = "FA26", bool expired = false)
            {
                var activity = StudentActivity(title);
                activity.ClubId = clubId;
                if (expired)
                {
                    activity.EndTimeUtc = DateTimeOffset.UtcNow.AddDays(-1);
                    activity.StartTimeUtc = activity.EndTimeUtc.AddHours(-1);
                }
                var application = new ActivityApplication { ClubId = clubId, CampusCode = clubId == 2 ? "HCM" : "HN", Status = "APPROVED", SemesterId = semester };
                db.AddRange(activity, application);
                await db.SaveChangesAsync();
                var action = new ActivityActionRule { ActivityId = activity.Id, DefinitionJson = "{\"expectedPeople\":1}" };
                var recruitment = new ActivityRecruitment { ActivityId = activity.Id, Status = status, Visibility = visibility, Eligibility = eligibility };
                db.AddRange(action, recruitment, new ActivityExecution { ActivityId = activity.Id, ApplicationId = application.Id, IsPublished = published });
                await db.SaveChangesAsync();
                var position = new ActivityRecruitmentPosition { RecruitmentId = recruitment.Id, ActionRuleId = action.Id, Capacity = 1, IsArchived = archived };
                db.Add(position);
                if (filled || actionFull)
                    db.Add(new ActivityStaffAssignment { ActivityId = activity.Id, ActionRuleId = action.Id, UserId = 105, PositionId = filled ? position.Id : null });
                await db.SaveChangesAsync();
            }

            await Add("Public vacancy");
            await Add("Member vacancy", clubId: 3, visibility: "PRIVATE", eligibility: "CLUB_MEMBERS");
            await Add("Private nonmember", visibility: "PRIVATE", eligibility: "CLUB_MEMBERS");
            await Add("Other campus", clubId: 2);
            await Add("Closed", status: "CLOSED");
            await Add("Unpublished", published: false);
            await Add("Archived position", archived: true);
            await Add("Filled position", filled: true);
            await Add("Staffed by direct assignment", actionFull: true);
            await Add("Inactive semester", semester: "OLD");
            await Add("Expired", expired: true);
        }

        const string endpoint = "/api/activities/recruitment-directory";
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var page = await client.GetFromJsonAsync<StudentActivityPage>(endpoint + "?page=1&pageSize=1");
        var second = await client.GetFromJsonAsync<StudentActivityPage>(endpoint + "?page=2&pageSize=1");
        Assert.Equal(2, page!.TotalItems);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(new[] { "Member vacancy", "Public vacancy" }, page.Items.Concat(second!.Items).Select(x => x.Title).Order().ToArray());
    }

    [Fact]
    public async Task Student_StartedRecurringSeriesStillShowsItsNextFutureSession()
    {
        await using var app = await CreateStudentActivityAppAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            var activity = StudentActivity("Recurring"); activity.StartTimeUtc = DateTimeOffset.UtcNow.AddDays(-3); activity.EndTimeUtc = DateTimeOffset.UtcNow.AddDays(-2);
            db.Activities.Add(activity); await db.SaveChangesAsync();
            db.Sessions.Add(new ActivitySession
            {
                ActivityId = activity.Id,
                SemesterId = "FA26",
                StartTimeUtc = DateTimeOffset.UtcNow.AddDays(2),
                EndTimeUtc = DateTimeOffset.UtcNow.AddDays(2).AddHours(1),
                OpensAt = DateTimeOffset.UtcNow.AddDays(2),
                ClosesAt = DateTimeOffset.UtcNow.AddDays(2).AddHours(1)
            });
            await db.SaveChangesAsync();
        }
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/v2/activities/feed?status=LIVE");
        Assert.Equal(1, response.GetProperty("items").GetArrayLength());
        var item = response.GetProperty("items")[0];
        Assert.Equal("LIVE", item.GetProperty("status").GetString());
        Assert.False(item.GetProperty("canRegister").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, item.GetProperty("nextSessionId").ValueKind);
        Assert.True(item.GetProperty("startTime").GetDateTimeOffset() < DateTimeOffset.UtcNow);
        Assert.True(item.GetProperty("nextSessionStartTimeUtc").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        var upcoming = await client.GetFromJsonAsync<JsonElement>("/api/v2/activities/feed?status=UPCOMING");
        Assert.Empty(upcoming.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Student_HistoryIsSelfOnlyAndSeparatesRegisteredVerifiedAndLegacy()
    {
        await using var app = await CreateStudentActivityAppAsync();
        await SeedStudentHistoryAsync(app);
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/users/me/activity-history?page=1&pageSize=20");
        Assert.Equal(2, response.GetProperty("totalItems").GetInt32());
        var items = response.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, x => x.GetProperty("isLegacy").GetBoolean() && x.GetProperty("verificationStatus").GetString() == "UNVERIFIED");
        Assert.Contains(items, x => !x.GetProperty("isLegacy").GetBoolean() && x.GetProperty("verificationStatus").GetString() == "VERIFIED");
        Assert.DoesNotContain("Other student's event", response.GetRawText());
        var filtered = await client.GetFromJsonAsync<JsonElement>("/api/users/me/activity-history?semesterId=FA26&verificationStatus=VERIFIED");
        Assert.Equal(1, filtered.GetProperty("totalItems").GetInt32());
    }

    [ClubManagerSqlFact]
    public async Task Student_SqlServerDiscoveryAndHistoryQueriesUseRealPagingAndPrivateDefaultMigration()
    {
        await using var database = await ManagerSqlDatabase.CreateAsync();
        await using var app = await CreateStudentActivityAppAsync(database.ConnectionString);
        await SeedStudentHistoryAsync(app);
        using var client = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v2/activities/feed?page=1&pageSize=1")).StatusCode);
        var history = await client.GetFromJsonAsync<JsonElement>("/api/users/me/activity-history?page=1&pageSize=1");
        Assert.Equal(2, history.GetProperty("totalItems").GetInt32());
        Assert.Equal(1, history.GetProperty("items").GetArrayLength());
    }

    private static ClubActivity StudentActivity(string title) => new()
    {
        ClubId = 1,
        ClubName = "Club 1",
        Title = title,
        Description = "Safe public description",
        Location = "Campus",
        PublicationStatus = "PUBLISHED",
        DiscoveryVisibility = "CAMPUS_PUBLIC",
        IsInternal = false,
        Eligibility = "CAMPUS_PUBLIC",
        SemesterId = "FA26",
        PillarWeightsJson = "[{\"pillar\":\"Academic\",\"weight\":1}]",
        RegistrationOpensAt = DateTimeOffset.UtcNow.AddDays(-1),
        RegistrationClosesAt = DateTimeOffset.UtcNow.AddDays(1),
        StartTimeUtc = DateTimeOffset.UtcNow.AddDays(2),
        EndTimeUtc = DateTimeOffset.UtcNow.AddDays(2).AddHours(1),
        Capacity = 100
    };

    private static async Task SeedStudentHistoryAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
        var canonical = StudentActivity("Own verified event"); var legacy = StudentActivity("Own historical event");
        var other = StudentActivity("Other student's event");
        db.Activities.AddRange(canonical, legacy, other); await db.SaveChangesAsync();
        var session = new ActivitySession
        {
            ActivityId = canonical.Id,
            SemesterId = "FA26",
            StartTimeUtc = DateTimeOffset.UtcNow.AddDays(-1),
            EndTimeUtc = DateTimeOffset.UtcNow.AddDays(-1).AddHours(1)
        };
        db.Sessions.Add(session); await db.SaveChangesAsync();
        db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = canonical.Id, UserId = 104, FullName = "Canonical student" });
        db.ActivityAttendances.AddRange(new ActivityAttendance
        {
            ActivityId = canonical.Id,
            SessionId = session.Id,
            UserId = 104,
            AttendanceDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            Status = AttendanceStatuses.Present,
            VerificationStatus = "VERIFIED"
        },
            new ActivityAttendance
            {
                ActivityId = legacy.Id,
                UserId = 104,
                AttendanceDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2)),
                Status = AttendanceStatuses.Present,
                VerificationStatus = "UNVERIFIED"
            },
            new ActivityAttendance
            {
                ActivityId = other.Id,
                UserId = 105,
                AttendanceDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-3)),
                Status = AttendanceStatuses.Present,
                VerificationStatus = "UNVERIFIED"
            });
        await db.SaveChangesAsync();
    }

    private static async Task<WebApplication> CreateStudentActivityAppAsync(string? connection = null, string studentCampusCode = "HN")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
            ["Security:InternalWorkflowToken"] = TestInternalWorkflowToken
        });
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ActivityDbContext>(o => { if (connection is null) o.UseInMemoryDatabase(database); else o.UseSqlServer(connection); });
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddAuthorization(o => o.AddPolicy(AuthPolicies.BusinessAccess, p => p.RequireAuthenticatedUser()));
        builder.Services.AddSingleton(new CurrentUserProfileClient(CreateFakeHttpClient(_ => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(new[] { new InternalUserProfile(104, "Canonical student", "student@example.invalid", studentCampusCode, true, false, null) }) }), builder.Configuration));
        builder.Services.AddSingleton(new ClubExperienceAuthorityClient(CreateFakeHttpClient(_ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new StudentClubScope([new(1, "C1", "Club 1", "Academic", "HN", false, false, null, Guid.NewGuid(), null),
                new(2, "C2", "Club 2", "Research", "HCM", false, false, null, Guid.NewGuid(), null),
                new(3, "C3", "Member club", "Academic", "HN", true, true, DateTimeOffset.UtcNow.AddYears(-1), Guid.NewGuid(), Guid.NewGuid()),
                new(4, "C4", "Cross-campus member club", "Academic", "HCM", true, true, DateTimeOffset.UtcNow.AddYears(-1), Guid.NewGuid(), Guid.NewGuid())], DateTimeOffset.UtcNow, "TEST_SCOPE_ONLY"))
        }), builder.Configuration));
        builder.Services.AddSingleton(new SemesterCatalogClient(CreateFakeHttpClient(request => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new SemesterReference(Guid.NewGuid(), "FA26", DateTimeOffset.UtcNow.AddDays(-30),
                DateTimeOffset.UtcNow.AddDays(30), request.RequestUri!.AbsolutePath.EndsWith("/FA26", StringComparison.Ordinal)))
        }), builder.Configuration));
        var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization();
        app.MapStudentActivityEndpoints(); app.MapStudentActivityHistoryEndpoints();
        if (connection is not null) { await using var scope = app.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<ActivityDbContext>().Database.MigrateAsync(); }
        await app.StartAsync(); return app;
    }
}

