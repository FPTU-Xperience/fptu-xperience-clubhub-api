using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AdminService.IntegrationTests;

public sealed class ActivityContestRewardTests
{
    [Fact]
    public async Task FinalContestTiesReceiveFreePrizesExactlyOnceAndLoserReceivesNothing()
    {
        var cosmetic = new ClubCosmeticDefinition { ClubId = 1, Kind = "BADGE", Label = "Contest winner", DefinitionJson = "{}", CreatedAt = DateTimeOffset.UtcNow };
        var reward = new ClubReward { ClubId = 1, Kind = "BADGE", Label = "Winner prize", Status = "PUBLISHED", Price = 500, GrantIdsJson = JsonSerializer.Serialize(new[] { cosmetic.Id }), CreatedAt = DateTimeOffset.UtcNow };
        var proof = new ContestAwardProof(501, 1, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1),
            [new(100, "First", 20, 1), new(101, "Tied first", 20, 1), new(102, "Third", 10, 3)], [new(1, 1, reward.Id)]);
        using var original = new AdminApiFactory();
        using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("ExperienceActivity").ConfigurePrimaryHttpMessageHandler(() => new ProofHandler(proof))));
        using var client = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            db.AddRange(cosmetic, reward, new ClubCreditWallet { UserId = 100, ClubId = 1, Spent = 7 });
            await db.SaveChangesAsync();
        }
        const string path = "/api/internal/contests/501/grant";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(path, null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "STUDENT-API-TEST-ONLY-INTERNAL-TOKEN");
        var first = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("granted").GetInt32());
        var retry = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(0, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("granted").GetInt32());
        await using var finalScope = factory.Services.CreateAsyncScope();
        var result = finalScope.ServiceProvider.GetRequiredService<AdminDbContext>();
        Assert.Equal(2, await result.Set<ActivityContestGrant>().CountAsync());
        Assert.Equal(new[] { 100, 101 }, await result.Set<ClubCosmeticOwnership>().OrderBy(x => x.UserId).Select(x => x.UserId).ToArrayAsync());
        Assert.All(await result.Set<ClubRewardRedemption>().ToArrayAsync(), x => { Assert.Equal(0, x.Amount); Assert.Equal("CONTEST_PRIZE_V1", x.PolicyVersion); });
        Assert.Equal(7, (await result.Set<ClubCreditWallet>().SingleAsync()).Spent);
        Assert.Empty(await result.Set<VerifiedContribution>().ToArrayAsync());
    }

    [Fact]
    public async Task PrizeGrantCannotRunWithoutFinalResultsFromActivityAuthority()
    {
        using var original = new AdminApiFactory();
        using var factory = original.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient("ExperienceActivity").ConfigurePrimaryHttpMessageHandler(() => new ProofHandler(null))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "STUDENT-API-TEST-ONLY-INTERNAL-TOKEN");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/internal/contests/501/grant", null)).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AdminDbContext>().Set<ActivityContestGrant>().ToArrayAsync());
    }

    private sealed class ProofHandler(ContestAwardProof? proof) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/internal/contests/501/awards", request.RequestUri!.AbsolutePath);
            Assert.Equal("STUDENT-API-TEST-ONLY-INTERNAL-TOKEN", request.Headers.GetValues("X-Internal-Workflow-Token").Single());
            return Task.FromResult(proof is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(proof) });
        }
    }
}
