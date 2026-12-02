using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using Microsoft.Extensions.DependencyInjection;

namespace AdminService.IntegrationTests;

public sealed class AuditHistoricalMetadataTests(AdminApiFactory factory) : IClassFixture<AdminApiFactory>
{
    [Fact]
    public async Task AuditFeedReturnsHistoricalNumericMetadataAndServerPagination()
    {
        var marker = "TESTER_MIXED_" + Guid.NewGuid().ToString("N");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            for (var i = 0; i < 9; i++) db.AuditRecords.Add(new AuditRecord
            {
                Id = Guid.NewGuid(), ActorSubjectId = "101", ActorRolesJson = "[\"ADMIN\"]", ActorEmail = "admin@example.test",
                Action = marker, ResourceType = "Club", CorrelationId = "test", TimestampUtc = DateTimeOffset.UtcNow.AddSeconds(-i),
                Outcome = "SUCCEEDED", MetadataJson = "{\"clubId\":1062,\"enabled\":true}"
            });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "admin");
        var first = await client.GetAsync($"/api/v1/admin/audit-events?search={marker}&page=1&pageSize=8");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var page = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(9, page.GetProperty("pagination").GetProperty("totalItems").GetInt32());
        Assert.Equal(8, page.GetProperty("items").GetArrayLength());
        Assert.Equal("1062", page.GetProperty("items")[0].GetProperty("metadata").GetProperty("clubId").GetString());
        var second = await client.GetFromJsonAsync<JsonElement>($"/api/v1/admin/audit-events?search={marker}&page=2&pageSize=8");
        Assert.Single(second.GetProperty("items").EnumerateArray());
    }
}
