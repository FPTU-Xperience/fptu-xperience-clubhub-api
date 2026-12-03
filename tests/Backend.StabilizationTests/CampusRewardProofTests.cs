using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Models;
using ClubReportHub.Shared.Experience;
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
