using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    [Fact]
    public async Task CampusPublicFilesRemainCampusScopedAndPrivateFilesStayProtectedAfterCompletion()
    {
        await using var f = await Fixture.Create(); var (_, clubActivity) = await f.Approved();
        int campusActivity = 0;
        await f.WithDb(async db =>
        {
            var original = await db.Activities.SingleAsync(); original.Status = ActivityStatuses.Completed; original.PublicationStatus = "COMPLETED"; original.DiscoveryVisibility = "CAMPUS_PUBLIC";
            var campus = new ClubActivity { ClubId = 0, OrganizerCampusCode = "HN", Title = "Campus public resources", Status = ActivityStatuses.Completed, PublicationStatus = "COMPLETED", DiscoveryVisibility = "CAMPUS_PUBLIC" };
            db.Activities.Add(campus); await db.SaveChangesAsync(); campusActivity = campus.Id;
        });
        using var staff = f.Client(202); using var manager = f.Client(200); using var student = f.Client(100); using var foreign = f.Client(203, AuthRoles.ClubMember);
        async Task<JsonElement> Upload(int id, string visibility, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/activities/{id}/resources/upload"); request.Headers.Add("Idempotency-Key", key);
            using var form = new MultipartFormDataContent(); var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4\n%%EOF")); file.Headers.ContentType = new("application/pdf");
            form.Add(file, "file", "closing-handout.pdf"); form.Add(new StringContent("DOCUMENT"), "kind"); form.Add(new StringContent("Closing handout"), "title"); form.Add(new StringContent(visibility), "visibility"); request.Content = form;
            var response = await (id == clubActivity ? manager : staff).SendAsync(request); Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return await Json(response);
        }
        var campusPublic = await Upload(campusActivity, "PUBLIC", "campus-public");
        var campusPrivate = await Upload(campusActivity, "CLUB", "campus-private");
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync(campusPublic.GetProperty("url").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(campusPrivate.GetProperty("url").GetString())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.GetAsync(campusPublic.GetProperty("url").GetString())).StatusCode);
        var clubPublic = await Upload(clubActivity, "PUBLIC", "club-public"); f.ClubActive = false;
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync(clubPublic.GetProperty("url").GetString())).StatusCode);
    }

    [Fact]
    public async Task ClubPauseRequiresCommittedProofCancelsOnlyAffectedFutureActivitiesAndReleasesBookingsExactlyOnce()
    {
        await using var f = await Fixture.Create(); var (_, activityId) = await f.Approved();
        var fundingId = Guid.NewGuid(); var message = new ClubPausedEvent(Guid.NewGuid(), Instant, 1, "HN", 202, "Roster emergency leadership pause");
        int resumedActivityId = 0, completedActivityId = 0;
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync(); activity.FundingReservationId = fundingId;
            var session = new ActivitySession { ActivityId = activityId, SemesterId = "FA2026", StartTimeUtc = Instant.AddDays(1), EndTimeUtc = Instant.AddDays(2) };
            db.Sessions.Add(session); await db.SaveChangesAsync();
            db.Add(new ActivityBooking { SessionId = session.Id, CampusCode = "HN", Status = "CONFIRMED", StartsAtUtc = Instant.AddDays(1), EndsAtUtc = Instant.AddDays(2), RequestedByUserId = 200 });
            var resumed = new ClubActivity { ClubId = 1, Title = "Created after reactivation", CreatedAtUtc = Instant.AddDays(2), StartTimeUtc = Instant.AddDays(4), EndTimeUtc = Instant.AddDays(5), Status = ActivityStatuses.Scheduled };
            var completed = new ClubActivity { ClubId = 1, Title = "Completed history", CreatedAtUtc = Instant.AddDays(-5), StartTimeUtc = Instant.AddDays(-3), EndTimeUtc = Instant.AddDays(-2), Status = ActivityStatuses.Completed };
            db.Activities.AddRange(resumed, completed); await db.SaveChangesAsync(); resumedActivityId = resumed.Id; completedActivityId = completed.Id;
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => f.Pause(message));
        await f.WithDb(async db => Assert.False(await db.ExperienceInbox.AnyAsync(x => x.EventId == message.EventId)));
        f.PauseProof = new(message.EventId, 1, "HN", Instant, Instant.AddDays(1));
        await f.Pause(message); await f.Pause(message);
        await f.WithDb(async db =>
        {
            Assert.Equal(ActivityStatuses.Cancelled, (await db.Activities.SingleAsync(x => x.Id == activityId)).Status);
            Assert.Equal(ActivityStatuses.Scheduled, (await db.Activities.SingleAsync(x => x.Id == resumedActivityId)).Status);
            Assert.Equal(ActivityStatuses.Completed, (await db.Activities.SingleAsync(x => x.Id == completedActivityId)).Status);
            Assert.Equal("CANCELLED", (await db.Set<ActivityBooking>().SingleAsync()).Status);
            Assert.Equal("CANCELLED", (await db.Sessions.SingleAsync()).Status);
            var cancellation = Assert.Single(await db.OutboxMessages.Where(x => x.EventType == ExperienceRoutingKeys.SourceCancelled).ToArrayAsync());
            Assert.Equal(fundingId, JsonSerializer.Deserialize<ExperienceSourceCancelledEvent>(cancellation.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.FundingReservationId);
            Assert.Single(await db.ExperienceInbox.Where(x => x.EventId == message.EventId).ToArrayAsync());
        });
        using var staff = f.Client(202); using var foreign = f.Client(203);
        var status = await staff.GetFromJsonAsync<JsonElement>($"/api/activities/clubs/1/pause-effects/{message.EventId}");
        Assert.Equal("APPLIED", status.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.GetAsync($"/api/activities/clubs/1/pause-effects/{message.EventId}")).StatusCode);
    }
    [Fact]
    public async Task CampusStaffCanFinishHistoricalClosingAfterClubPauseWithoutRestoringFormerManagersOrSelfApproval()
    {
        await using var f = await Fixture.Create(); var (_, id) = await f.Approved();
        await f.WithDb(async db => { var activity = await db.Activities.SingleAsync(); activity.Status = ActivityStatuses.Completed; activity.UpdatedAtUtc = Instant; await db.SaveChangesAsync(); });
        f.ClubActive = false;
        using var manager = f.Client(200); using var staff = f.Client(202); using var foreign = f.Client(203); using var independent = f.Client(204, AuthRoles.StudentAffairsAdmin);
        var path = $"/api/activities/{id}/closing-report";
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.GetAsync(path)).StatusCode);
        var current = await staff.GetFromJsonAsync<JsonElement>(path); Assert.True(current.GetProperty("canSubmit").GetBoolean());
        var submitted = await Send(staff, HttpMethod.Post, path, new { summary = "Preserved historical activity results", improvements = "Independent closing review after continuity transition" }, "historical-closing");
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        var version = (await Json(submitted)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(staff, HttpMethod.Post, path + "/approve", new { expectedVersion = version, note = "Cannot self-review" }, "self-close")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(independent, HttpMethod.Post, path + "/approve", new { expectedVersion = version, note = "Independent verified closing" }, "independent-close")).StatusCode);
    }
}
