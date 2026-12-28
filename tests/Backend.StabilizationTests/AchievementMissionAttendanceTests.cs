using System.Net;
using System.Net.Http.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Models;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Backend.StabilizationTests;

public sealed class AchievementMissionAttendanceTests
{
    [Fact]
    public async Task SourceReturnsVerifiedZeroXpAttendanceInTheSelectedCampusAndSemester()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Security:InternalWorkflowToken"] = "test-mission-source" });
        builder.Services.AddDbContext<ActivityDbContext>(options => options.UseSqlite(sqlite));
        await using var app = builder.Build();
        app.MapAchievementMissionSourceEndpoints();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.AddRange(new ClubActivity { Id = 10, ClubId = 0, OrganizerCampusCode = "HCM", SemesterId = "FALL2026" },
                new ClubActivity { Id = 11, ClubId = 0, OrganizerCampusCode = "HCM", SemesterId = "SPRING2027" },
                new ClubActivity { Id = 12, ClubId = 0, OrganizerCampusCode = "HAN", SemesterId = "FALL2026" },
                new ClubActivity { Id = 13, ClubId = 0, OrganizerCampusCode = "HCM", SemesterId = "FALL2026", PublicationStatus = "CANCELLED" });
            var first = new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);
            db.AddRange(new ActivitySession { Id = 51, ActivityId = 10, StartTimeUtc = first, EndTimeUtc = first.AddHours(1) },
                new ActivitySession { Id = 52, ActivityId = 10, StartTimeUtc = first.AddDays(1), EndTimeUtc = first.AddDays(1).AddHours(1), Status = "CANCELLED" });
            db.AddRange(Row(10, 51, 20, "VERIFIED", AttendanceStatuses.Present),
                Row(10, 51, 21, "UNVERIFIED", AttendanceStatuses.Present),
                Row(10, 51, 22, "VERIFIED", AttendanceStatuses.Absent),
                Row(10, 52, 23, "VERIFIED", AttendanceStatuses.Present),
                Row(11, null, 24, "VERIFIED", AttendanceStatuses.Present),
                Row(12, null, 25, "VERIFIED", AttendanceStatuses.Present),
                Row(13, null, 26, "VERIFIED", AttendanceStatuses.Present));
            await db.SaveChangesAsync();
        }

        await app.StartAsync();
        using var client = app.GetTestClient();
        const string path = "/api/internal/achievement-missions/attendance";
        var input = new MissionAttendanceQuery(new(0, "HCM", ["FALL2026"], [10, 11, 12, 13]), []);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, input)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "test-mission-source");
        using var response = await client.PostAsJsonAsync(path, input);
        response.EnsureSuccessStatusCode();
        var page = (await response.Content.ReadFromJsonAsync<MissionAttendancePage>())!;
        Assert.Equal(20, page.NextUserId);
        var present = Assert.Single(page.Items);
        Assert.Equal(20, present.UserId);
        Assert.Equal(10, present.ActivityId);
    }

    private static ActivityAttendance Row(int activityId, int? sessionId, int userId, string verification, string status) =>
        new()
        {
            ActivityId = activityId, SessionId = sessionId, UserId = userId, VerificationStatus = verification,
            Status = status, RecognitionStatus = "NOT_REQUESTED", AttendanceDate = new(2026, 12, 10),
            CheckedInAtUtc = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero)
        };
}
