using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AdminService.Auditing;
using AdminService.Data;
using ClubReportHub.Shared.Auth;
using ClubService.Data;
using ClubService.Endpoints;
using ClubService.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Backend.StabilizationTests;

public sealed class TesterSessionRegressionTests
{
    private const string Key = "Tester-Session-Regression-Only-Long-20261201";

    [Fact]
    public void HistoricalAuditMetadataKeepsMixedJsonValuesReadable()
    {
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(), ActorSubjectId = "1", ActorRolesJson = "[\"ADMIN\"]",
            Action = "CLUB_UPDATED", ResourceType = "Club", CorrelationId = "test",
            Outcome = "SUCCEEDED", MetadataJson = """{"clubId":1062,"approved":true,"reason":"test","missing":null,"source":{"id":7}}"""
        };
        var result = EfAuditService.ToAuditEvent(record);
        Assert.Equal("1062", result.Metadata["clubId"]);
        Assert.Equal("true", result.Metadata["approved"]);
        Assert.Equal("test", result.Metadata["reason"]);
        Assert.Null(result.Metadata["missing"]);
        Assert.Equal("{\"id\":7}", result.Metadata["source"]);
        record.MetadataJson = "malformed historical metadata";
        Assert.Equal(record.MetadataJson, EfAuditService.ToAuditEvent(record).Metadata["_unparsed"]);
    }

    [Fact]
    public async Task CampusDirectoryCannotBeBroadenedAndForeignStaffCannotReadPrivateClubDetail()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub", ["Jwt:Audience"] = "ClubReportHub.Client", ["Jwt:SigningKey"] = Key
        });
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ClubDbContext>(options => options.UseInMemoryDatabase(database));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization(); app.MapClubEndpoints();
        int foreignId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            var local = Club("LOCAL", CampusCodes.Hanoi); var foreign = Club("FOREIGN", CampusCodes.HoChiMinh);
            db.Clubs.AddRange(local, foreign); await db.SaveChangesAsync(); foreignId = foreign.Id;
        }
        await app.StartAsync();
        foreach (var role in new[] { AuthRoles.StudentAffairsAdmin, AuthRoles.ClubMember })
        {
            using var client = app.GetTestClient(); client.DefaultRequestHeaders.Authorization = Bearer(role, CampusCodes.Hanoi);
            var response = await client.GetFromJsonAsync<JsonElement>("/api/clubs?active=true");
            Assert.Single(response.EnumerateArray());
            Assert.Equal("LOCAL", response[0].GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/clubs?campus=HCM")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/clubs?campus=GLOBAL")).StatusCode);
            if (role == AuthRoles.StudentAffairsAdmin)
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/clubs/{foreignId}")).StatusCode);
        }
        using var admin = app.GetTestClient(); admin.DefaultRequestHeaders.Authorization = Bearer(AuthRoles.Admin, CampusCodes.Hanoi);
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/clubs")).GetArrayLength());
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/clubs?campus=HCM")).EnumerateArray());
    }

    private static Club Club(string code, string campus) => new()
    {
        Code = code, Name = code, Description = "Campus scope regression", Category = ClubCategories.Academic,
        ContactEmail = code + "@example.test", CampusCode = campus, IsActive = true
    };

    private static AuthenticationHeaderValue Bearer(string role, string campus)
    {
        var token = new JwtSecurityToken("ClubReportHub", "ClubReportHub.Client",
            [new Claim(JwtRegisteredClaimNames.Sub, "202"), new Claim(ClaimTypes.Role, role), new Claim("campus", campus)],
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
        return new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }
}
