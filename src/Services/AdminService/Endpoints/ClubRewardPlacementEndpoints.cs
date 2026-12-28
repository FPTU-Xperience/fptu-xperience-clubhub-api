using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdminService.Data;
using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Endpoints;

public static partial class ClubCreditEndpoints
{
    private static void MapRewardPlacements(RouteGroupBuilder group)
    {
        group.MapGet("/rewards/tenure", ReadTenureRewards).AllowAnonymous();
        group.MapPut("/rewards/tenure/{rewardId:guid}", SetTenureReward).RequireAuthorization(AdminPolicies.AnyActor);
        group.MapDelete("/rewards/tenure/{rewardId:guid}", RemoveTenureReward).RequireAuthorization(AdminPolicies.AnyActor);
        group.MapGet("/rewards/activities/{activityId:int}", ReadActivityRewards).RequireAuthorization(AdminPolicies.AnyActor);
        group.MapPut("/rewards/activities/{activityId:int}/{rewardId:guid}", AttachActivityReward).RequireAuthorization(AdminPolicies.AnyActor);
        group.MapDelete("/rewards/activities/{activityId:int}/{rewardId:guid}", RemoveActivityReward).RequireAuthorization(AdminPolicies.AnyActor);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record TenureInput(int Months);

    private static IQueryable<ClubReward> PublishedClubRewards(AdminDbContext db, int clubId) =>
        db.Set<ClubReward>().Where(x => x.ClubId == clubId && x.Status == "PUBLISHED");

    private static async Task<Dictionary<Guid, object>> RewardCards(
        AdminDbContext db, ClubReward[] rewards, DateTimeOffset now, CancellationToken ct)
    {
        var ids = rewards.SelectMany(Grants).Distinct().ToArray();
        var definitions = await db.Set<ClubCosmeticDefinition>().AsNoTracking().Where(x => ids.Contains(x.Id)).ToArrayAsync(ct);
        return rewards.ToDictionary(x => x.Id, x => Reward(x, definitions, now));
    }

    private static async Task<IResult> ReadTenureRewards(int clubId, Guid? gift, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var authenticated = http.User.Identity?.IsAuthenticated == true;
        var userId = authenticated ? (int?)http.User.GetUserId() : null;
        var club = await Club(clubId, userId, http, ct);
        if (club is not { IsActive: true }) return Results.NotFound();
        var manager = authenticated && await Manage(clubId, http, ct);
        var now = Now(http);
        var published = PublishedClubRewards(db, clubId);
        var rules = await (from rule in db.Set<ClubTenureReward>().AsNoTracking()
                           join reward in published on rule.RewardId equals reward.Id
                           where rule.ClubId == clubId
                           orderby rule.Months, reward.Label, rule.RewardId
                           select new { rule.Months, Reward = reward }).AsNoTracking().ToArrayAsync(ct);
        var featured = gift.HasValue ? await published.AsNoTracking().SingleOrDefaultAsync(x => x.Id == gift, ct) : null;
        var cards = await RewardCards(db, rules.Select(x => x.Reward).Concat(featured is null ? [] : [featured])
            .DistinctBy(x => x.Id).ToArray(), now, ct);
        var joinedAt = club.IsApprovedMember ? club.JoinedAt : null;
        var rewardIds = rules.Select(x => x.Reward.Id).ToArray();
        var receipts = joinedAt.HasValue
            ? await db.Set<ClubRewardRedemption>().AsNoTracking().Where(x => x.ClubId == clubId && x.UserId == userId && rewardIds.Contains(x.RewardId))
                .Select(x => new { x.RewardId, x.CreatedAt }).ToDictionaryAsync(x => x.RewardId, x => x.CreatedAt, ct)
            : [];
        return Results.Ok(new
        {
            canManage = manager,
            joinedAt,
            featured = featured is null ? null : cards[featured.Id],
            items = rules.Select(rule =>
            {
                var eligibleAt = joinedAt.HasValue ? (DateTimeOffset?)ClubTenureRewardDelivery.EligibleAt(joinedAt.Value, rule.Months) : null;
                return new
                {
                    rule.Months,
                    reward = cards[rule.Reward.Id],
                    eligibleAt,
                    receivedAt = receipts.TryGetValue(rule.Reward.Id, out var received) ? (DateTimeOffset?)received : null,
                    eligible = eligibleAt.HasValue && eligibleAt <= now
                };
            })
        });
    }

    private static async Task<IResult> SetTenureReward(int clubId, Guid rewardId, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!await Manage(clubId, http, ct)) return Results.Forbid();
        if (await Club(clubId, null, http, ct) is not { IsActive: true }) return Results.NotFound();
        var input = await BoundedJsonRequest.ReadAsync<TenureInput>(http, 2048, ct);
        if (input.Months is < 1 or > 120)
            return ApiOperations.Error(400, "INVALID_TENURE_MONTHS", "Chọn mốc từ 1 đến 120 tháng.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            if (!await PublishedClubRewards(db, clubId).AnyAsync(x => x.Id == rewardId, ct)) return Results.NotFound();
            var rule = await db.Set<ClubTenureReward>().FindAsync([clubId, rewardId], ct);
            if (rule is null)
                db.Add(new ClubTenureReward { ClubId = clubId, RewardId = rewardId, Months = input.Months });
            else rule.Months = input.Months;
            return Results.NoContent();
        }, ct);
    }

    private static async Task<IResult> RemoveTenureReward(int clubId, Guid rewardId, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!await Manage(clubId, http, ct)) return Results.Forbid();
        return await ApiOperations.ExecuteAsync(http, db, new { rewardId }, async () =>
        {
            var rule = await db.Set<ClubTenureReward>().FindAsync([clubId, rewardId], ct);
            if (rule is not null) db.Remove(rule);
            return Results.NoContent();
        }, ct);
    }

    private sealed record ActivityRewardScope(int Id, int ClubId);

    private static async Task<IResult?> CheckActivityRewardAccess(
        int clubId, int activityId, bool manager, HttpContext http, CancellationToken ct)
    {
        try
        {
            if (manager)
            {
                var scope = await http.RequestServices.GetRequiredService<ActivitySourceClient>().GetScopeAsync(activityId, ct);
                return scope is not null && scope.ActivityId == activityId && scope.ClubId == clubId ? null : Results.NotFound();
            }

            // Use the same visibility and campus checks as the student detail page.
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v2/activities/{activityId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", http.GetBearerToken());
            using var response = await http.RequestServices.GetRequiredService<IHttpClientFactory>()
                .CreateClient("ExperienceActivity").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return Results.NotFound();
            response.EnsureSuccessStatusCode();
            var detail = await response.Content.ReadFromJsonAsync<ActivityRewardScope>(ct);
            return detail is not null && detail.Id == activityId && detail.ClubId == clubId ? null : Results.NotFound();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            return ApiOperations.Error(503, "ACTIVITY_REWARD_SCOPE_UNAVAILABLE", "Chưa xác nhận được quyền xem hoạt động. Hãy thử lại.");
        }
    }

    private static async Task<IResult> ReadActivityRewards(int clubId, int activityId, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await Club(clubId, null, http, ct) is not { IsActive: true }) return Results.NotFound();
        var manager = await Manage(clubId, http, ct);
        if (await CheckActivityRewardAccess(clubId, activityId, manager, http, ct) is { } error) return error;
        var rewards = await (from link in db.Set<ActivityClubReward>()
                             join reward in PublishedClubRewards(db, clubId) on link.RewardId equals reward.Id
                             where link.ClubId == clubId && link.ActivityId == activityId
                             orderby reward.Label, reward.Id
                             select reward).AsNoTracking().ToArrayAsync(ct);
        var cards = await RewardCards(db, rewards, Now(http), ct);
        return Results.Ok(new { canManage = manager, items = rewards.Select(x => cards[x.Id]) });
    }

    private static async Task<IResult> AttachActivityReward(int clubId, int activityId, Guid rewardId, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!await Manage(clubId, http, ct)) return Results.Forbid();
        if (await Club(clubId, null, http, ct) is not { IsActive: true }) return Results.NotFound();
        if (await CheckActivityRewardAccess(clubId, activityId, true, http, ct) is { } error) return error;
        return await ApiOperations.ExecuteAsync(http, db, new { rewardId }, async () =>
        {
            if (!await PublishedClubRewards(db, clubId).AnyAsync(x => x.Id == rewardId, ct)) return Results.NotFound();
            if (!await db.Set<ActivityClubReward>().AnyAsync(x => x.ActivityId == activityId && x.RewardId == rewardId, ct))
                db.Add(new ActivityClubReward { ActivityId = activityId, ClubId = clubId, RewardId = rewardId });
            return Results.NoContent();
        }, ct);
    }

    private static async Task<IResult> RemoveActivityReward(int clubId, int activityId, Guid rewardId, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!await Manage(clubId, http, ct)) return Results.Forbid();
        if (await CheckActivityRewardAccess(clubId, activityId, true, http, ct) is { } error) return error;
        return await ApiOperations.ExecuteAsync(http, db, new { rewardId }, async () =>
        {
            var link = await db.Set<ActivityClubReward>().SingleOrDefaultAsync(x => x.ClubId == clubId && x.ActivityId == activityId && x.RewardId == rewardId, ct);
            if (link is not null) db.Remove(link);
            return Results.NoContent();
        }, ct);
    }
}
