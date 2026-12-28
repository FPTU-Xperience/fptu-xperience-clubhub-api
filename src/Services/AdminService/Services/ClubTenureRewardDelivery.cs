using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Services;

public sealed record ClubTenureMember(int UserId, DateTimeOffset JoinedAt);

public sealed class ClubTenureRewardDelivery(
    AdminDbContext db, IHttpClientFactory clients, IConfiguration configuration, SchoolAccountClient accounts, TimeProvider clock)
{
    internal const string Policy = "CLUB_TENURE_REWARD_V1";

    public static DateTimeOffset EligibleAt(DateTimeOffset joinedAt, int months) =>
        joinedAt.ToOffset(TimeSpan.FromHours(7)).AddMonths(months);

    private IQueryable<ClubTenureReward> PublishedRules() =>
        from rule in db.Set<ClubTenureReward>().AsNoTracking()
        join reward in db.Set<ClubReward>().AsNoTracking() on rule.RewardId equals reward.Id
        where reward.ClubId == rule.ClubId && reward.Status == "PUBLISHED"
        select rule;

    public Task<int[]> ClubIdsAsync(CancellationToken ct) =>
        PublishedRules().Select(x => x.ClubId).Distinct().ToArrayAsync(ct);

    public async Task ReconcileAsync(int clubId, CancellationToken ct)
    {
        var months = await PublishedRules().Where(x => x.ClubId == clubId).Select(x => x.Months).ToArrayAsync(ct);
        if (months.Length == 0) return;
        var minimumMonths = months.Min();
        var now = clock.GetUtcNow();
        var afterUserId = 0;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"api/internal/experience/clubs/{clubId}/tenure-members?afterUserId={afterUserId}");
            var secret = configuration["Security:InternalWorkflowToken"];
            if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("Club authority is unconfigured.");
            request.Headers.Add("X-Internal-Workflow-Token", secret);
            using var response = await clients.CreateClient("ExperienceClub").SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<ClubTenureMember[]>(ct)
                ?? throw new HttpRequestException("Invalid club tenure member page.");
            if (page.Length == 0) return;
            if (page.Any(x => x.UserId <= afterUserId || x.JoinedAt == default) || page.Select(x => x.UserId).Distinct().Count() != page.Length)
                throw new HttpRequestException("Invalid club tenure member cursor.");
            afterUserId = page.Max(x => x.UserId);
            var eligibleMembers = page.Where(x => EligibleAt(x.JoinedAt, minimumMonths) <= now).ToArray();
            var ids = eligibleMembers.Select(x => x.UserId).ToArray();
            var active = (await accounts.UsersAsync(ids, ct)).Where(x => x.IsActive && !x.IsLocked).Select(x => x.UserId).ToHashSet();
            foreach (var member in eligibleMembers.Where(x => active.Contains(x.UserId)))
                await GrantDueAsync(clubId, member, now, ct);
        }
    }

    private Task GrantDueAsync(int clubId, ClubTenureMember member, DateTimeOffset now, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            try
            {
                var rules = await (from rule in PublishedRules()
                                   join reward in db.Set<ClubReward>().AsNoTracking() on rule.RewardId equals reward.Id
                                   where rule.ClubId == clubId && !db.Set<ClubRewardRedemption>()
                                       .Any(x => x.UserId == member.UserId && x.RewardId == rule.RewardId)
                                   orderby rule.Months, rule.RewardId
                                   select new { rule.Months, Reward = reward }).ToArrayAsync(ct);
                var due = rules.Where(x => EligibleAt(member.JoinedAt, x.Months) <= now).Select(x => x.Reward).ToArray();
                if (due.Length == 0) return;
                var grantIds = due.ToDictionary(x => x.Id, x => JsonSerializer.Deserialize<Guid[]>(x.GrantIdsJson) ?? []);
                var allIds = grantIds.Values.SelectMany(x => x).Distinct().ToArray();
                var definitions = (await db.Set<ClubCosmeticDefinition>().AsNoTracking()
                    .Where(x => x.ClubId == clubId && allIds.Contains(x.Id)).Select(x => x.Id).ToArrayAsync(ct)).ToHashSet();
                var owned = (await db.Set<ClubCosmeticOwnership>().AsNoTracking()
                    .Where(x => x.UserId == member.UserId && allIds.Contains(x.CosmeticId)).Select(x => x.CosmeticId).ToArrayAsync(ct)).ToHashSet();
                var wallet = await db.Set<ClubCreditWallet>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.UserId == member.UserId && x.ClubId == clubId, ct);
                var effects = await ClubCreditLedger.Source(db, member.UserId, clubId).ToListAsync(ct);
                var balance = ClubCreditLedger.Calculate(member.UserId, clubId, effects, wallet);
                foreach (var reward in due)
                {
                    var ids = grantIds[reward.Id];
                    if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || !ids.All(definitions.Contains)) continue;
                    var receipt = new ClubRewardRedemption
                    {
                        RewardId = reward.Id,
                        UserId = member.UserId,
                        ClubId = clubId,
                        Amount = 0,
                        GrantIdsJson = reward.GrantIdsJson,
                        RewardLabel = reward.Label,
                        RewardVersion = reward.Version,
                        PolicyVersion = Policy,
                        WalletVersion = balance.Version,
                        BalanceAfter = balance.Available,
                        SourceRevision = balance.SourceRevision,
                        CreatedAt = now
                    };
                    db.Add(receipt);
                    db.AddRange(ids.Where(owned.Add).Select(id => new ClubCosmeticOwnership
                    {
                        UserId = member.UserId,
                        CosmeticId = id,
                        ReceiptId = receipt.Id,
                        AcquiredAt = now
                    }).ToArray());
                }
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        });
}

public sealed class ClubTenureRewardWorker(IServiceScopeFactory scopes, ILogger<ClubTenureRewardWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var delivery = scope.ServiceProvider.GetRequiredService<ClubTenureRewardDelivery>();
                foreach (var clubId in await delivery.ClubIdsAsync(stoppingToken))
                {
                    try { await delivery.ReconcileAsync(clubId, stoppingToken); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Tenure reward delivery for club {ClubId} will retry", clubId);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Tenure reward delivery will retry");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
