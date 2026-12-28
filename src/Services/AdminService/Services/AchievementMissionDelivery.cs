using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Services;

internal sealed class AchievementMissionDelivery(AdminDbContext db, IHttpClientFactory clients, IConfiguration configuration,
    ClubExperienceAuthorityClient clubs, SchoolAccountClient accounts, TimeProvider clock)
{
    internal const string Attendance = "ATTENDANCE";
    internal const string Tenure = "TENURE";
    internal const string Policy = "ACHIEVEMENT_MISSION_V1";

    internal static MissionActivityOption[] Activities(AchievementMission mission) =>
        JsonSerializer.Deserialize<MissionActivityOption[]>(mission.ActivitiesJson) ?? [];

    internal static MissionActivityQuery ActivityScope(AchievementMission mission) =>
        new(mission.ClubId, mission.CampusCode,
            mission.SemesterId is Guid id && mission.SemesterCode is string code ? [code, id.ToString("D")] : [],
            Activities(mission).Select(x => x.Id).ToArray());

    internal async Task<MissionActivityPage> OptionsAsync(MissionActivityQuery input, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "api/internal/achievement-missions/activities");
        request.Content = JsonContent.Create(input);
        return await Send<MissionActivityPage>("ExperienceActivity", request, ct);
    }

    private async Task<MissionAttendancePage> AttendanceAsync(MissionActivityQuery scope, int[] userIds,
        int after, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "api/internal/achievement-missions/attendance");
        request.Content = JsonContent.Create(new MissionAttendanceQuery(scope, userIds, after));
        return await Send<MissionAttendancePage>("ExperienceActivity", request, ct);
    }

    internal static int CountActivities(IEnumerable<MissionAttendanceRow> rows, DateTimeOffset? joinedAt) =>
        rows.Where(row => joinedAt is null || row.AttendedAt >= joinedAt.Value).Select(row => row.ActivityId).Distinct().Count();

    internal static int CountMonths(DateTimeOffset joined, DateTimeOffset now, int target)
    {
        var months = 0;
        while (months < target && ClubTenureRewardDelivery.EligibleAt(joined, months + 1) <= now) months++;
        return months;
    }

    internal async Task<Dictionary<Guid, int>> StudentProgressAsync(AchievementMission[] missions,
        IReadOnlyDictionary<int, DateTimeOffset> memberships, int userId, CancellationToken ct)
    {
        var progress = new Dictionary<Guid, int>();
        var now = clock.GetUtcNow();
        foreach (var mission in missions.Where(m => m.Kind == Tenure))
            if (mission.TenureClubId is int club && memberships.TryGetValue(club, out var joined))
                progress[mission.Id] = CountMonths(joined, now, mission.Target);

        foreach (var group in missions.Where(m => m.Kind == Attendance && (m.ClubId == 0 || memberships.ContainsKey(m.ClubId)))
                     .GroupBy(x => new { x.ClubId, x.SemesterId, x.ActivitiesJson }))
        {
            var page = await AttendanceAsync(ActivityScope(group.First()), [userId], 0, ct);
            var joined = group.Key.ClubId > 0 ? memberships[group.Key.ClubId] : (DateTimeOffset?)null;
            var count = CountActivities(page.Items, joined);
            foreach (var mission in group) progress[mission.Id] = Math.Min(mission.Target, count);
        }
        return progress;
    }

    internal Task<Guid[]> PublishedIdsAsync(CancellationToken ct) =>
        (from mission in db.Set<AchievementMission>().AsNoTracking()
         join reward in db.Set<ClubReward>().AsNoTracking() on mission.RewardId equals reward.Id
         where mission.Published && (reward.Status == "PUBLISHED" || reward.Status == "MISSION")
         select mission.Id).ToArrayAsync(ct);

    internal async Task ReconcileAsync(Guid missionId, CancellationToken ct)
    {
        var mission = await db.Set<AchievementMission>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == missionId && x.Published, ct);
        if (mission is null) return;
        var membershipClubId = mission.TenureClubId ?? (mission.ClubId > 0 ? mission.ClubId : (int?)null);
        if (membershipClubId is int clubId)
        {
            var club = await clubs.GetAsync(clubId, null, ct);
            if (club is not { IsActive: true } || club.CampusCode != mission.CampusCode) return;
            for (var cursor = 0; ;)
            {
                using var request = Request(HttpMethod.Get, $"api/internal/experience/clubs/{clubId}/tenure-members?afterUserId={cursor}");
                var members = await Send<ClubTenureMember[]>("ExperienceClub", request, ct);
                if (members.Length == 0) break;
                if (members.Any(m => m.UserId <= cursor || m.JoinedAt == default) ||
                    members.Select(m => m.UserId).Distinct().Count() != members.Length)
                    throw new HttpRequestException("Invalid club membership cursor.");
                cursor = members.Max(m => m.UserId);
                if (mission.Kind == Tenure)
                {
                    var now = clock.GetUtcNow();
                    await DeliverAsync(mission, members.Where(m => CountMonths(m.JoinedAt, now, mission.Target) >= mission.Target)
                        .Select(m => m.UserId).ToArray(), ct);
                    continue;
                }

                foreach (var batch in members.Chunk(100))
                {
                    var page = await AttendanceAsync(ActivityScope(mission), batch.Select(m => m.UserId).ToArray(), 0, ct);
                    var joined = batch.ToDictionary(m => m.UserId, m => m.JoinedAt);
                    var eligible = page.Items.GroupBy(row => row.UserId)
                        .Where(rows => joined.TryGetValue(rows.Key, out var at) && CountActivities(rows, at) >= mission.Target)
                        .Select(rows => rows.Key).ToArray();
                    await DeliverAsync(mission, eligible, ct);
                }
            }
            return;
        }

        for (var cursor = 0; ;)
        {
            var page = await AttendanceAsync(ActivityScope(mission), [], cursor, ct);
            if (page.NextUserId == 0) break;
            if (page.NextUserId <= cursor) throw new HttpRequestException("Invalid attendance cursor.");
            cursor = page.NextUserId;
            var eligible = page.Items.GroupBy(row => row.UserId).Where(rows => CountActivities(rows, null) >= mission.Target)
                .Select(rows => rows.Key).ToArray();
            await DeliverAsync(mission, eligible, ct);
        }
    }

    private async Task DeliverAsync(AchievementMission mission, int[] eligible, CancellationToken ct)
    {
        if (eligible.Length == 0) return;
        var awarded = await db.Set<AchievementMissionAward>().Where(x => x.MissionId == mission.Id && eligible.Contains(x.UserId))
            .Select(x => x.UserId).ToArrayAsync(ct);
        var candidates = await accounts.UsersAsync(eligible.Except(awarded), ct);
        foreach (var account in candidates.Where(x => x.IsStudent && x.IsActive && !x.IsLocked && x.CampusCode == mission.CampusCode))
            await GrantAsync(mission, account.UserId, ct);
    }

    internal Task GrantAsync(AchievementMission proof, int userId, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            try
            {
                var mission = await db.Set<AchievementMission>().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == proof.Id && x.Published && x.Version == proof.Version, ct);
                if (mission is null || await db.Set<AchievementMissionAward>().AnyAsync(x => x.MissionId == mission.Id && x.UserId == userId, ct)) return;
                var reward = await db.Set<ClubReward>().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == mission.RewardId && x.ClubId == mission.ClubId && x.Status == (mission.ClubId == 0 ? "MISSION" : "PUBLISHED"), ct);
                if (reward is null) return;

                var now = clock.GetUtcNow();
                var receipt = await db.Set<ClubRewardRedemption>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.UserId == userId && x.RewardId == reward.Id, ct);
                if (receipt is null)
                {
                    var ids = JsonSerializer.Deserialize<Guid[]>(reward.GrantIdsJson) ?? [];
                    var definitions = await db.Set<ClubCosmeticDefinition>().CountAsync(x => x.ClubId == mission.ClubId && ids.Contains(x.Id), ct);
                    if (ids.Length == 0 || definitions != ids.Length) return;

                    var wallet = await db.Set<ClubCreditWallet>().AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId && x.ClubId == mission.ClubId, ct);
                    var effects = await ClubCreditLedger.Source(db, userId, mission.ClubId).ToListAsync(ct);
                    var balance = ClubCreditLedger.Calculate(userId, mission.ClubId, effects, wallet);
                    receipt = new ClubRewardRedemption
                    {
                        RewardId = reward.Id,
                        UserId = userId,
                        ClubId = mission.ClubId,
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
                    var owned = await db.Set<ClubCosmeticOwnership>().Where(x => x.UserId == userId && ids.Contains(x.CosmeticId))
                        .Select(x => x.CosmeticId).ToArrayAsync(ct);
                    db.AddRange(ids.Except(owned).Select(id => new ClubCosmeticOwnership
                    {
                        UserId = userId, CosmeticId = id, ReceiptId = receipt.Id, AcquiredAt = now
                    }));
                }
                db.Add(new AchievementMissionAward { MissionId = mission.Id, UserId = userId, ReceiptId = receipt.Id, AwardedAt = now });
                await db.SaveChangesAsync(ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
            }
            finally { db.ChangeTracker.Clear(); }
        });

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var secret = configuration["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("Mission authority is unconfigured.");
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Internal-Workflow-Token", secret);
        return request;
    }

    private async Task<T> Send<T>(string client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await clients.CreateClient(client).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new HttpRequestException("Invalid mission source response.");
    }
}

internal sealed class AchievementMissionWorker(IServiceScopeFactory scopes, ILogger<AchievementMissionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var delivery = scope.ServiceProvider.GetRequiredService<AchievementMissionDelivery>();
                foreach (var id in await delivery.PublishedIdsAsync(stoppingToken))
                {
                    try { await delivery.ReconcileAsync(id, stoppingToken); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Achievement mission {MissionId} delivery will retry", id);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Achievement mission delivery will retry");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
