using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Models;
using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
namespace Backend.StabilizationTests;
public sealed class CampusRewardProofTests
{
    [Fact]
    public async Task TaggedRewardsMatchAcrossSchoolAndClubsAndGrantOnlyOnceToAnEligibleStudent()
    {
        await using var activities = new SqliteConnection("Data Source=:memory:");
        await activities.OpenAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Security:InternalWorkflowToken"] = "campus-test-token" });
        builder.Services.AddDbContext<ActivityDbContext>(options => options.UseSqlite(activities));
        await using var app = builder.Build();
        app.MapCampusRewardProofEndpoints();
        await app.StartAsync();

        var semester = new Semester { SemesterCode = "FALL2026" };
        var tagged = DiscoveryTags.Store(new DiscoveryTagSelection(Custom: ["thethao"]));
        using (var scope = app.Services.CreateScope())
        {
            var source = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            await source.Database.EnsureCreatedAsync();
            source.Activities.AddRange(
                Event(11, 0, "HCM", semester.SemesterCode, tagged),
                Event(12, 2, null, semester.Id.ToString("D"), tagged),
                Event(13, 3, null, semester.SemesterCode, tagged),
                Event(14, 0, "HAN", semester.SemesterCode, tagged),
                Event(15, 0, "HCM", "SPRING2027", tagged),
                Event(16, 0, "HCM", semester.SemesterCode, null),
                Event(17, 0, "HCM", semester.SemesterCode, tagged, "CANCELLED"),
                Event(18, 0, "HCM", semester.SemesterCode, tagged, "DRAFT"));
            source.ActivityAttendances.AddRange(
                CheckIn(11, 21), CheckIn(12, 21), CheckIn(12, 22), CheckIn(11, 23),
                CheckIn(13, 24), CheckIn(14, 24), CheckIn(15, 24), CheckIn(16, 24), CheckIn(17, 24), CheckIn(18, 24),
                CheckIn(11, 25, "UNVERIFIED"), CheckIn(12, 26, status: AttendanceStatuses.Absent), CheckIn(11, 27));
            await source.SaveChangesAsync();
        }

        using var internalClient = app.GetTestClient();
        const string path = "/api/internal/campus-rewards/tagged-attendance";
        var request = new TaggedRewardAttendanceQuery("HCM", [semester.SemesterCode, semester.Id.ToString("D")], "#THETHAO", [2], 0);
        Assert.Equal(HttpStatusCode.Unauthorized, (await internalClient.PostAsJsonAsync(path, request)).StatusCode);

        await using var adminConnection = new SqliteConnection("Data Source=:memory:");
        await adminConnection.OpenAsync();
        await using var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>().UseSqlite(adminConnection).Options);
        await db.Database.EnsureCreatedAsync();
        var cosmetic = new ClubCosmeticDefinition { Label = "Sắc thể thao", Kind = "COLOR" };
        var reward = new ClubReward { Status = "PUBLISHED", CreatedBy = 8, Label = cosmetic.Label, GrantIdsJson = JsonSerializer.Serialize(new[] { cosmetic.Id }) };
        var rule = new CampusReward
        {
            Id = reward.Id, CampusCode = "HCM", SemesterId = semester.SemesterCode,
            Condition = CampusRewardTag.Condition, ActivityTag = CampusRewardTag.Normalize(" #THETHAO "), Stock = 1
        };
        db.AddRange(semester, cosmetic, reward, rule);
        await db.SaveChangesAsync();

        using var authority = new HttpClient(new TaggedRewardAuthority()) { BaseAddress = new Uri("http://authority") };
        var clients = new TestClientFactory(app.GetTestServer());
        var service = new CampusRewardService(db, clients, builder.Configuration,
            new CurrentUserProfileClient(authority, builder.Configuration),
            new StudentExperienceSourceClient(clients, builder.Configuration),
            new ClubExperienceAuthorityClient(authority, builder.Configuration),
            new SchoolAccountClient(authority, builder.Configuration));
        Assert.Null(await service.ValidateRuleAsync(rule, CancellationToken.None));
        Assert.Equal("ACTIVITY_TAG_INVALID", await service.ValidateRuleAsync(new CampusReward
        {
            CampusCode = "HCM", Condition = CampusRewardTag.Condition, ActivityTag = "#"
        }, CancellationToken.None));

        internalClient.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "campus-test-token");
        using var evidence = await internalClient.PostAsJsonAsync(path, request);
        evidence.EnsureSuccessStatusCode();
        var page = (await evidence.Content.ReadFromJsonAsync<TaggedRewardAttendancePage>())!;
        Assert.Equal(new[] { 21, 21, 22, 23, 27 }, page.Items.Select(item => item.UserId).OrderBy(id => id));
        Assert.Equal(1, await service.ReconcileAsync(reward.Id, CancellationToken.None));
        Assert.Equal(0, await service.ReconcileAsync(reward.Id, CancellationToken.None));
        var grant = await db.Set<CampusRewardGrant>().SingleAsync();
        Assert.Equal(21, grant.UserId);
        Assert.Equal(21, (await db.Set<ClubCosmeticOwnership>().SingleAsync()).UserId);
        Assert.Equal(0m, (await db.Set<ClubRewardRedemption>().SingleAsync()).Amount);
        using var proof = JsonDocument.Parse(grant.ProofJson);
        Assert.Equal(11, proof.RootElement.GetProperty("activityId").GetInt32());
        Assert.Equal("THETHAO", proof.RootElement.GetProperty("activityTag").GetString());

        static ClubActivity Event(int id, int clubId, string? campus, string semester, string? tags, string publication = "PUBLISHED") =>
            new() { Id = id, ClubId = clubId, OrganizerCampusCode = campus, SemesterId = semester, TagSelectionJson = tags, PublicationStatus = publication };

        static ActivityAttendance CheckIn(int activityId, int student, string verification = "VERIFIED", string status = AttendanceStatuses.Present) =>
            new() { ActivityId = activityId, UserId = student, VerificationStatus = verification, Status = status };
    }

    private sealed class TestClientFactory(TestServer server) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => server.CreateClient();
    }

    private sealed class TaggedRewardAuthority : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object response;
            if (request.RequestUri!.AbsolutePath.EndsWith("/club-scope"))
            {
                var scope = (await request.Content!.ReadFromJsonAsync<StudentClubScopeRequest>(ct))!;
                Assert.Equal("HCM", scope.CampusCode);
                response = new StudentClubScope([
                    new(2, "C2", "C2", "SPORTS", "HCM", false, false, null, Guid.NewGuid(), null),
                    new(3, "C3", "C3", "SPORTS", "HAN", false, false, null, Guid.NewGuid(), null)
                ], DateTimeOffset.UtcNow, "fixture");
            }
            else
            {
                var query = (await request.Content!.ReadFromJsonAsync<SchoolAccountQuery>(ct))!;
                response = query.UserIds!.Select(id => new SchoolAccount(id, "student@example.test", "Student",
                    id == 27 ? "HAN" : "HCM", true, id == 23, id != 22, true)).ToArray();
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }

    [Fact]
    public async Task ProofIsInternalSchoolScopedAndExcludesUnverifiedOrCancelledSessions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Security:InternalWorkflowToken"] = "campus-test-token" });
        builder.Services.AddDbContext<ActivityDbContext>(o => o.UseSqlite(connection));
        await using var app = builder.Build(); app.MapCampusRewardProofEndpoints(); await app.StartAsync();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>(); await db.Database.EnsureCreatedAsync();
            db.Activities.AddRange(new ClubActivity { Id = 901, ClubId = 0, Title = "Campus", OrganizerCampusCode = "HAN", SemesterId = "FA26", PublicationStatus = "PUBLISHED", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 902, ClubId = 1, Title = "Club", PublicationStatus = "PUBLISHED" });
            db.Sessions.AddRange(new ActivitySession { Id = 91, ActivityId = 901, Status = "COMPLETED" }, new ActivitySession { Id = 92, ActivityId = 901, Status = "CANCELLED", StartTimeUtc = DateTimeOffset.UtcNow.AddDays(-1), EndTimeUtc = DateTimeOffset.UtcNow });
            db.ActivityAttendances.AddRange(new ActivityAttendance { ActivityId = 901, SessionId = 91, UserId = 301, VerificationStatus = "VERIFIED" },
                new ActivityAttendance { ActivityId = 901, SessionId = 91, UserId = 302, VerificationStatus = "UNVERIFIED" },
                new ActivityAttendance { ActivityId = 901, SessionId = 92, UserId = 303, VerificationStatus = "VERIFIED" });
            db.Add(new ActivityContest { ActivityId = 901, Enabled = true, ResultsJson = JsonSerializer.Serialize(new[] { new ContestStanding(301, "First", 10, 1) }) }); await db.SaveChangesAsync();
        }
        var client = app.GetTestClient(); const string path = "/api/internal/campus-rewards/activities/901";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "campus-test-token");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/internal/campus-rewards/activities/902")).StatusCode);
        var proof = (await client.GetFromJsonAsync<CampusActivityRewardProof>(path))!; Assert.Equal(new[] { 301 }, proof.VerifiedUsers); Assert.Empty(proof.Standings);
        using (var scope = app.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>(); (await db.Set<ActivityContest>().SingleAsync()).FinalizedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(); }
        proof = (await client.GetFromJsonAsync<CampusActivityRewardProof>(path))!; Assert.Single(proof.Standings); Assert.NotNull(proof.ContestVersion);
        using (var scope = app.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>(); (await db.Activities.SingleAsync(x => x.Id == 901)).PublicationStatus = "CANCELLED"; await db.SaveChangesAsync(); }
        proof = (await client.GetFromJsonAsync<CampusActivityRewardProof>(path))!; Assert.False(proof.Available); Assert.Empty(proof.VerifiedUsers); Assert.Empty(proof.Standings);
    }
}
