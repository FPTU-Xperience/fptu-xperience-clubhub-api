using System.Net;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    [Fact]
    public async Task ReturnedApplicationRemainsInManagerInboxWithReasonAndSemesterFilter()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200); using var reviewer = f.Client(202);
        var draft = await Json(await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "draft-returned"));
        var id = draft.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit-returned")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review",
            new { expectedVersion = 2, decision = "REVISION_REQUESTED", reason = "Update the planned schedule" }, "return-to-club")).StatusCode);
        var inbox = await Json(await manager.GetAsync("/api/activity-applications?clubId=1&semesterId=FA2026&status=REVISION_REQUESTED&page=1&pageSize=10"));
        Assert.Equal(1, inbox.GetProperty("totalItems").GetInt32());
        var row = inbox.GetProperty("items")[0];
        Assert.Equal(id, row.GetProperty("id").GetInt32());
        Assert.Equal("Update the planned schedule", row.GetProperty("reviewReason").GetString());
        Assert.True(row.GetProperty("capabilities").GetProperty("canEdit").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.GetAsync("/api/activity-applications?clubId=1&semesterId=UNKNOWN")).StatusCode);
        using var wrongCampus = f.Client(203);
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongCampus.GetAsync("/api/activity-applications?clubId=1&semesterId=FA2026")).StatusCode);
    }

    [Fact]
    public async Task ApprovalOfExpiredPlanExplainsRevisionAndDoesNotCreateAnActivity()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200); using var reviewer = f.Client(202);
        var draft = await Json(await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "draft-expired"));
        var id = draft.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit-expired")).StatusCode);
        f.Clock.Utc = Instant.AddDays(10);
        var response = await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", new { expectedVersion = 2, decision = "APPROVED" }, "approve-expired");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("APPLICATION_SCHEDULE_EXPIRED", await response.Content.ReadAsStringAsync());
        await f.WithDb(async db => Assert.Empty(await db.Activities.ToArrayAsync()));
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review",
            new { expectedVersion = 2, decision = "REVISION_REQUESTED", reason = "Update expired dates" }, "return-expired")).StatusCode);
    }
}
