using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubService.Data;
using ClubService.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task MembershipLifecycle_DeclinePreservesHistoryAndAllowsANewInvitationInTheSameSemester()
    {
        await using var app = await CreateMembershipLifecycleAppAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            (await db.ClubMemberships.SingleAsync()).IsDeleted = true;
            await db.SaveChangesAsync();
        }

        using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var student = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        using var other = CreateAdminContractClient(app, 105, AuthRoles.ClubMember);
        var invitation = new { userId = 104, fullName = "Canonical student", role = "CLUB_MEMBER", semesterId = "FALL2026" };
        var initial = await manager.PostAsJsonAsync("/api/clubs/1/members", invitation);
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        var id = (await initial.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var endpoint = $"/api/clubs/me/membership-applications/{id}/decline-invitation";
        var before = await student.GetFromJsonAsync<JsonElement>("/api/clubs/me/membership-applications");
        Assert.True(before[0].GetProperty("canDeclineInvitation").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(endpoint, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await student.PostAsync(endpoint, null)).StatusCode);

        var reinvited = await manager.PostAsJsonAsync("/api/clubs/1/members", invitation);
        Assert.Equal(HttpStatusCode.Created, reinvited.StatusCode);
        var newId = (await reinvited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.NotEqual(id, newId);
        Assert.Equal(HttpStatusCode.OK, (await student.PostAsync(endpoint, null)).StatusCode);

        var join = new { gender = "OTHER", reason = "Join", acceptedClubRules = true, committedToParticipate = true, invitationId = id };
        Assert.Equal(HttpStatusCode.Conflict, (await student.PostAsJsonAsync("/api/clubs/1/join", join)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await student.PostAsJsonAsync("/api/clubs/1/join", join with { invitationId = newId })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await student.PostAsync($"/api/clubs/me/membership-applications/{newId}/decline-invitation", null)).StatusCode);

        var history = await student.GetFromJsonAsync<JsonElement>("/api/clubs/me/membership-applications");
        var declined = Assert.Single(history.EnumerateArray(), row => row.GetProperty("status").GetString() == "DECLINED");
        Assert.Equal(id, declined.GetProperty("applicationId").GetInt32());
        Assert.False(declined.GetProperty("canDeclineInvitation").GetBoolean());
        await using var verify = app.Services.CreateAsyncScope();
        var context = verify.ServiceProvider.GetRequiredService<ClubDbContext>();
        Assert.Single(await context.MembershipActions.Where(action => action.MembershipId == id && action.Action == "DECLINE_INVITATION" && action.ActorUserId == 104).ToListAsync());
        Assert.Equal(ClubMembershipStatuses.Pending, (await context.ClubMemberships.SingleAsync()).Status);
    }
}
