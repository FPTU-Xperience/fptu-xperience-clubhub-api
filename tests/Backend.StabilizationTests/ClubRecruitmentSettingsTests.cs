using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClubReportHub.Shared.Auth;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task RecruitmentSettingIsVisibleAfterOwnerClosesAndReopensClub()
    {
        await using var app = await CreateClubManagerAppAsync();
        using var owner = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var viewer = CreateAdminContractClient(app, 101, AuthRoles.ClubMember);
        foreach (var open in new[] { false, true })
        {
            var saved = await owner.PutAsJsonAsync("/api/clubs/1", new { isRecruiting = open });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var detail = await viewer.GetFromJsonAsync<JsonElement>("/api/clubs/1");
            Assert.Equal(open, detail.GetProperty("isRecruiting").GetBoolean());
            Assert.Equal("Original", detail.GetProperty("name").GetString());
        }
    }

    [Theory]
    [InlineData(101, AuthRoles.ClubManager)]
    [InlineData(102, AuthRoles.ClubManager)] // former owner
    [InlineData(104, AuthRoles.ClubMember)]
    public async Task RecruitmentSettingRequiresActiveOwnershipOfThisClub(int actor, string role)
    {
        await using var app = await CreateClubManagerAppAsync();
        using var client = CreateAdminContractClient(app, actor, role);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/clubs/1", new { isRecruiting = false })).StatusCode);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/clubs/1")).GetProperty("isRecruiting").GetBoolean());
    }

    [Fact]
    public async Task RecruitmentSettingRejectsMixedPayloadAndCannotReactivateClub()
    {
        await using var app = await CreateClubManagerAppAsync();
        using var owner = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync("/api/clubs/1", new { isRecruiting = false, isActive = false })).StatusCode);
        Assert.True((await owner.GetFromJsonAsync<JsonElement>("/api/clubs/1")).GetProperty("isRecruiting").GetBoolean());
        using var admin = CreateAdminContractClient(app, 900, AuthRoles.StudentAffairsAdmin);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/clubs/1", new { isActive = false, isRecruiting = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync("/api/clubs/1", new { isRecruiting = true })).StatusCode);
    }
}