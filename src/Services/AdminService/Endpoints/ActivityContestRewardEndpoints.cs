using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Endpoints;

public static class ActivityContestRewardEndpoints
{
    public static void MapActivityContestRewardEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/internal/contests/rewards/{clubId:int}", Catalog).ExcludeFromDescription();
        app.MapPost("/api/internal/contests/{activityId:int}/grant", Grant).ExcludeFromDescription();
    }

    private static async Task<IResult> Catalog(int clubId, AdminDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Unauthorized();
        return Results.Ok(await db.Set<ClubReward>().AsNoTracking().Where(x => x.ClubId == clubId && x.Status == "PUBLISHED" && !db.Set<CampusReward>().Any(c => c.Id == x.Id))
            .Select(x => new ContestPrizeDefinition(x.Id, x.ClubId, x.Label)).ToArrayAsync(ct));
    }

    private static async Task<IResult> Grant(int activityId, AdminDbContext db, HttpContext http, IConfiguration configuration, IHttpClientFactory clients, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Unauthorized();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/contests/{activityId}/awards");
        request.Headers.Add("X-Internal-Workflow-Token", configuration["Security:InternalWorkflowToken"]);
        using var response = await clients.CreateClient("ExperienceActivity").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return ApiOperations.Error(409, "CONTEST_NOT_FINAL", "The activity authority has not confirmed final contest results.");
        var proof = await response.Content.ReadFromJsonAsync<ContestAwardProof>(ct);
        if (proof is null || proof.ActivityId != activityId || proof.Version == Guid.Empty || proof.FinalizedAt > DateTimeOffset.UtcNow
            || proof.Standings.Select(x => x.UserId).Distinct().Count() != proof.Standings.Count
            || proof.Standings.Any(x => x.UserId <= 0 || x.Rank <= 0))
            return ApiOperations.Error(502, "INVALID_CONTEST_PROOF", "The contest award proof is invalid.");
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var now = http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
            var existing = await db.Set<ActivityContestGrant>().Where(x => x.ActivityId == activityId).ToArrayAsync(ct);
            if (existing.Any(x => x.ContestVersion != proof.Version))
                return ApiOperations.Error(409, "CONTEST_ALREADY_AWARDED", "Prizes were already granted for a different final snapshot.");
            var count = 0;
            foreach (var winner in proof.Standings)
                foreach (var prize in proof.Prizes.Where(x => winner.Rank >= x.FromRank && winner.Rank <= x.ToRank))
                {
                    if (existing.Any(x => x.UserId == winner.UserId && x.RewardId == prize.RewardId)) continue;
                    var reward = await db.Set<ClubReward>().SingleOrDefaultAsync(x => x.Id == prize.RewardId && x.ClubId == proof.ClubId && !db.Set<CampusReward>().Any(c => c.Id == x.Id), ct);
                    if (reward is not { Status: "PUBLISHED" })
                        return ApiOperations.Error(409, "CONTEST_REWARD_UNAVAILABLE", "A configured prize is no longer published; delivery will retry.");
                    var ids = JsonSerializer.Deserialize<Guid[]>(reward.GrantIdsJson) ?? [];
                    if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || await db.Set<ClubCosmeticDefinition>()
                        .CountAsync(x => ids.Contains(x.Id) && x.ClubId == proof.ClubId, ct) != ids.Length)
                        return ApiOperations.Error(409, "INVALID_CONTEST_REWARD", "A configured prize has invalid cosmetic grants.");
                    var owned = await db.Set<ClubCosmeticOwnership>().Where(x => x.UserId == winner.UserId && ids.Contains(x.CosmeticId))
                        .Select(x => x.CosmeticId).ToArrayAsync(ct);
                    var receipt = await db.Set<ClubRewardRedemption>().SingleOrDefaultAsync(x => x.UserId == winner.UserId && x.RewardId == reward.Id, ct);
                    if (receipt is null)
                    {
                        var wallet = await db.Set<ClubCreditWallet>().AsNoTracking().SingleOrDefaultAsync(x => x.UserId == winner.UserId && x.ClubId == proof.ClubId, ct);
                        var effects = await ClubCreditLedger.Source(db, winner.UserId, proof.ClubId).ToListAsync(ct);
                        var balance = ClubCreditLedger.Calculate(winner.UserId, proof.ClubId, effects, wallet);
                        receipt = new ClubRewardRedemption
                        {
                            RewardId = reward.Id,
                            UserId = winner.UserId,
                            ClubId = proof.ClubId,
                            Amount = 0,
                            GrantIdsJson = reward.GrantIdsJson,
                            RewardLabel = reward.Label,
                            RewardVersion = reward.Version,
                            PolicyVersion = "CONTEST_PRIZE_V1",
                            WalletVersion = balance.Version,
                            BalanceAfter = balance.Available,
                            SourceRevision = balance.SourceRevision,
                            CreatedAt = now
                        };
                        db.Add(receipt);
                    }
                    db.AddRange(ids.Except(owned).Select(id => new ClubCosmeticOwnership
                    { UserId = winner.UserId, CosmeticId = id, ReceiptId = receipt.Id, AcquiredAt = now }));
                    db.Add(new ActivityContestGrant
                    {
                        ActivityId = activityId,
                        ClubId = proof.ClubId,
                        ContestVersion = proof.Version,
                        UserId = winner.UserId,
                        Rank = winner.Rank,
                        RewardId = reward.Id,
                        ReceiptId = receipt.Id,
                        AwardedAt = now,
                        AlreadyOwned = owned.Length == ids.Length
                    });
                    count++;
                }
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return Results.Ok(new { activityId, proof.Version, granted = count, total = existing.Length + count, status = "AWARDED" });
        });
    }
}
