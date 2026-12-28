using System.Text.Json;
using AdminService.Data;
using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Endpoints;

internal static class AchievementMissionEndpoints
{
    private sealed record MissionInput(int ClubId, string? Semester, string Title, string? Description, string Kind,
        int Target, int? TenureClubId, int[]? ActivityIds, Guid RewardId);
    private sealed record StateInput(Guid Version, bool Published);
    private sealed record ManagementScope(string CampusCode, Semester? Semester);

    internal static void MapAchievementMissionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/achievement-missions").RequireAuthorization(AdminPolicies.AnyActor)
            .AddEndpointFilter<CampusRewardAuthorityFilter>();
        group.MapGet("", List);
        group.MapGet("/options", Options);
        group.MapPost("", Create);
        group.MapPatch("/{id:guid}/state", UpdateState);
    }

    private static async Task<SchoolAccount?> Actor(HttpContext http, CancellationToken ct)
    {
        var accounts = http.RequestServices.GetRequiredService<SchoolAccountClient>();
        var account = (await accounts.UsersAsync([http.User.GetUserId()], ct)).SingleOrDefault();
        return account is { IsActive: true, IsLocked: false } && !string.IsNullOrWhiteSpace(account.CampusCode) ? account : null;
    }

    private static async Task<ManagementScope?> Manage(int clubId, string? semester, HttpContext http,
        AdminDbContext db, CancellationToken ct)
    {
        var actor = await Actor(http, ct);
        if (actor is null) return null;
        var isAdmin = http.User.IsInRole(AuthRoles.Admin);
        if (clubId == 0)
        {
            if (!isAdmin && !http.User.IsInRole(AuthRoles.StudentAffairsAdmin)) return null;
            if (string.IsNullOrWhiteSpace(semester)) return new(actor.CampusCode, null);
            var code = semester.Trim().ToUpperInvariant();
            var termId = Guid.TryParse(code, out var parsed) ? parsed : Guid.Empty;
            var term = await db.Semesters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == termId || x.SemesterCode == code, ct);
            return term is null ? null : new(actor.CampusCode, term);
        }

        if (clubId < 0) return null;
        var access = http.RequestServices.GetRequiredService<ClubAccessClient>();
        if (!isAdmin && !(await access.GetMyAccessAsync(http.GetBearerToken(), ct, true)).Any(x => x.ClubId == clubId && x.CanManage))
            return null;
        var club = await http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>().GetAsync(clubId, null, ct);
        return club is { IsActive: true } && club.CampusCode == actor.CampusCode ? new(club.CampusCode, null) : null;
    }

    private static IQueryable<ClubReward> Rewards(AdminDbContext db, int clubId, string campusCode)
    {
        var rewards = db.Set<ClubReward>().AsNoTracking().Where(x => x.ClubId == clubId && x.Status == "PUBLISHED");
        return clubId != 0 ? rewards :
            rewards.Where(x => db.Set<CampusReward>().Any(rule => rule.Id == x.Id && rule.CampusCode == campusCode));
    }

    private static async Task<IResult> Options(int? clubId, string? semester, string? kind, int? page, string? search,
        HttpContext http, AdminDbContext db, AchievementMissionDelivery delivery, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var id = clubId ?? 0;
        var scope = await Manage(id, semester, http, db, ct);
        if (scope is null) return Results.Forbid();
        if (id == 0 && scope.Semester is null || page is < 1 or > 10000 || search?.Length > 120) return Results.BadRequest();
        if (kind == "activities" && id == 0)
        {
            var term = scope.Semester!;
            return Results.Ok(await delivery.OptionsAsync(new(0, scope.CampusCode, [term.SemesterCode, term.Id.ToString("D")],
                [], search?.Trim(), page ?? 1), ct));
        }
        if (kind is not null) return Results.BadRequest();
        var rewards = await Rewards(db, id, scope.CampusCode).OrderBy(x => x.Label).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.Label }).ToArrayAsync(ct);
        var clubs = id == 0
            ? (await http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>().StudentScopeAsync(http.User.GetUserId(), scope.CampusCode, ct))
                .Clubs.Where(x => x.CampusCode == scope.CampusCode).OrderBy(x => x.ClubName).Select(x => new { x.ClubId, x.ClubName }).ToArray()
            : [];
        return Results.Ok(new { rewards, clubs });
    }

    private static async Task<IResult> Create(MissionInput input, HttpContext http, AdminDbContext db,
        AchievementMissionDelivery delivery, ClubExperienceAuthorityClient clubs, TimeProvider clock, CancellationToken ct)
    {
        var scope = await Manage(input.ClubId, input.Semester, http, db, ct);
        if (scope is null) return Results.Forbid();
        var title = input.Title?.Trim() ?? "";
        var description = input.Description?.Trim() ?? "";
        var ids = input.ActivityIds ?? [];
        var isClub = input.ClubId > 0;
        var attendance = input.Kind == AchievementMissionDelivery.Attendance;
        var tenure = input.Kind == AchievementMissionDelivery.Tenure;
        if ((!isClub && scope.Semester is null) || title.Length is < 1 or > 100 || description.Length > 1000 ||
            !(attendance || tenure) || input.Target < 1 || input.Target > (attendance ? 50 : 120) ||
            ids.Length > 50 || ids.Distinct().Count() != ids.Length || ids.Any(x => x <= 0) ||
            (attendance && !isClub ? ids.Length < input.Target : ids.Length != 0) ||
            (tenure && !isClub ? input.TenureClubId is null or <= 0 : input.TenureClubId is not null))
            return ApiOperations.Error(400, "INVALID_MISSION", "Kiểm tra tên, loại nhiệm vụ, mục tiêu và phạm vi đã chọn.");

        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var reward = await Rewards(db, input.ClubId, scope.CampusCode).SingleOrDefaultAsync(x => x.Id == input.RewardId, ct);
            if (reward is null) return ApiOperations.Error(400, "INVALID_MISSION_REWARD", "Chọn phần quà đã công bố trong đúng phạm vi.");
            var now = clock.GetUtcNow();
            var mission = new AchievementMission
            {
                ClubId = input.ClubId, CampusCode = scope.CampusCode, SemesterCode = scope.Semester?.SemesterCode, SemesterId = scope.Semester?.Id,
                Title = title, Description = description, Kind = input.Kind, Target = input.Target, RewardId = reward.Id,
                CreatedBy = http.User.GetUserId(), CreatedAt = now
            };
            if (tenure)
            {
                var clubId = isClub ? input.ClubId : input.TenureClubId!.Value;
                var club = await clubs.GetAsync(clubId, null, ct);
                if (club is not { IsActive: true } || club.CampusCode != scope.CampusCode)
                    return ApiOperations.Error(400, "INVALID_TENURE_CLUB", "Chọn CLB đang hoạt động tại cơ sở của bạn.");
                mission.TenureClubId = clubId;
                mission.TenureClubName = club.Name;
            }
            if (ids.Length > 0)
            {
                var activities = await delivery.OptionsAsync(AchievementMissionDelivery.ActivityScope(mission) with { ActivityIds = ids }, ct);
                if (activities.Items.Length != ids.Length) return ApiOperations.Error(400, "INVALID_MISSION_ACTIVITIES", "Chọn hoạt động cấp trường thuộc học kỳ và cơ sở đã chọn.");
                mission.ActivitiesJson = JsonSerializer.Serialize(activities.Items);
            }
            if (!isClub)
            {
                var copy = new ClubReward
                {
                    ClubId = 0, Label = reward.Label, Description = reward.Description, Kind = reward.Kind,
                    GrantIdsJson = reward.GrantIdsJson, Status = "MISSION", CreatedAt = now, CreatedBy = mission.CreatedBy
                };
                db.Add(copy);
                mission.RewardId = copy.Id;
            }
            db.Add(mission);
            return Results.Ok(new { mission.Id, mission.Version });
        }, ct);
    }

    private static async Task<IResult> UpdateState(Guid id, StateInput input, HttpContext http, AdminDbContext db, CancellationToken ct)
    {
        var original = await db.Set<AchievementMission>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (original is null) return Results.NotFound();
        if ((await Manage(original.ClubId, original.SemesterCode, http, db, ct))?.CampusCode != original.CampusCode)
            return Results.Forbid();
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var mission = await db.Set<AchievementMission>().SingleAsync(x => x.Id == id, ct);
            if (mission.Version != input.Version)
                return ApiOperations.Error(409, "MISSION_CHANGED", "Nhiệm vụ đã được cập nhật. Tải lại danh sách rồi thử lại.");
            if (input.Published && mission.ClubId > 0 && !await Rewards(db, mission.ClubId, mission.CampusCode).AnyAsync(x => x.Id == mission.RewardId, ct))
                return ApiOperations.Error(409, "MISSION_REWARD_UNAVAILABLE", "Công bố lại phần thưởng trước khi mở nhiệm vụ.");
            mission.Published = input.Published;
            mission.Version = Guid.NewGuid();
            return Results.Ok(new { mission.Id, mission.Version, mission.Published });
        }, ct);
    }

    private static async Task<IResult> List(int? clubId, string? scope, bool? manage, string? semester, int? page,
        HttpContext http, AdminDbContext db, AchievementMissionDelivery delivery, ClubExperienceAuthorityClient clubs, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (clubId < 0 || scope is not (null or "SCHOOL" or "CLUB") || page is < 1 or > 100000) return Results.BadRequest();
        var actor = await Actor(http, ct);
        if (actor is null) return Results.Forbid();
        var query = db.Set<AchievementMission>().AsNoTracking().Where(x => x.CampusCode == actor.CampusCode);
        IReadOnlyList<StudentClubMetadata> metadata = [];
        var memberships = new Dictionary<int, DateTimeOffset>();
        var userAwards = db.Set<AchievementMissionAward>().AsNoTracking().Where(x => x.UserId == actor.UserId);
        var management = manage == true;
        if (management)
        {
            var access = await Manage(clubId ?? 0, semester, http, db, ct);
            if (access is null) return Results.Forbid();
            query = query.Where(x => x.ClubId == (clubId ?? 0));
            if (access.Semester is not null) query = query.Where(x => x.SemesterId == access.Semester.Id);
        }
        else
        {
            if (!actor.IsStudent) return Results.Forbid();
            if (clubId > 0 || scope == "CLUB")
                query = query.Where(x => x.ClubId > 0 && (clubId == null || x.ClubId == clubId));
            else
                query = query.Where(x => x.ClubId == 0);
            var candidates = query.Where(x => x.Published || userAwards.Any(award => award.MissionId == x.Id));
            if (await candidates.AnyAsync(ct) || clubId > 0)
            {
                metadata = (await clubs.StudentScopeAsync(actor.UserId, actor.CampusCode, ct)).Clubs;
                memberships = metadata.Where(x => x.IsApprovedMember && x.JoinedAt.HasValue && x.CampusCode == actor.CampusCode)
                    .ToDictionary(x => x.ClubId, x => x.JoinedAt!.Value);
                if (clubId > 0 && !metadata.Any(x => x.ClubId == clubId && x.CampusCode == actor.CampusCode)) return Results.NotFound();
                if (clubId is null && scope == "CLUB")
                {
                    var ids = memberships.Keys.ToArray();
                    candidates = candidates.Where(x => ids.Contains(x.ClubId) || userAwards.Any(award => award.MissionId == x.Id));
                }
            }
            query = candidates;
        }

        var index = page ?? 1;
        const int size = 20;
        var rows = await (from mission in query
                          join reward in db.Set<ClubReward>().AsNoTracking() on mission.RewardId equals reward.Id
                          orderby mission.CreatedAt descending, mission.Id
                          select new { Mission = mission, Reward = reward }).Skip((index - 1) * size).Take(size + 1).ToArrayAsync(ct);
        var items = rows.Take(size).ToArray();
        var missionIds = items.Select(x => x.Mission.Id).ToArray();
        var grants = items.Select(x => x.Reward).DistinctBy(x => x.Id)
            .ToDictionary(x => x.Id, x => JsonSerializer.Deserialize<Guid[]>(x.GrantIdsJson) ?? []);
        var cosmeticIds = grants.Values.SelectMany(x => x).Distinct().ToArray();
        var definitions = await db.Set<ClubCosmeticDefinition>().AsNoTracking()
            .Where(x => cosmeticIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var awards = management ? new Dictionary<Guid, DateTimeOffset>() :
            await userAwards.Where(x => missionIds.Contains(x.MissionId)).ToDictionaryAsync(x => x.MissionId, x => x.AwardedAt, ct);
        var counts = management
            ? await db.Set<AchievementMissionAward>().Where(x => missionIds.Contains(x.MissionId)).GroupBy(x => x.MissionId)
                .Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct)
            : [];
        var progress = management ? new Dictionary<Guid, int>() : await delivery.StudentProgressAsync(items
            .Select(x => x.Mission).Where(x => !awards.ContainsKey(x.Id) && x.Published).ToArray(), memberships, actor.UserId, ct);
        return Results.Ok(new
        {
            page = index,
            hasMore = rows.Length > size,
            items = items.Select(item =>
            {
                var mission = item.Mission;
                var earned = awards.TryGetValue(mission.Id, out var awardedAt);
                var ready = item.Reward.Status == (mission.ClubId == 0 ? "MISSION" : "PUBLISHED");
                var count = earned ? mission.Target : progress.GetValueOrDefault(mission.Id);
                return new
                {
                    mission.Id, mission.Version, mission.Title, mission.Description, mission.Kind, mission.Target, mission.Published,
                    mission.ClubId, clubName = metadata.FirstOrDefault(m => m.ClubId == mission.ClubId)?.ClubName,
                    mission.SemesterCode, mission.TenureClubId, mission.TenureClubName, activities = AchievementMissionDelivery.Activities(mission),
                    reward = new
                    {
                        item.Reward.Id, item.Reward.Label, item.Reward.Kind, available = ready,
                        grants = grants[item.Reward.Id].Where(id => definitions.TryGetValue(id, out var definition) && definition.ClubId == item.Reward.ClubId)
                            .Select(id => definitions[id]).Select(row => new
                            {
                                cosmeticId = row.Id, issuerClubId = row.ClubId, row.Kind, row.Label,
                                definition = JsonSerializer.Deserialize<JsonElement>(row.DefinitionJson)
                            })
                    },
                    current = count, percent = count * 100 / mission.Target,
                    needsMembership = !management && !earned && (mission.TenureClubId ?? mission.ClubId) > 0 && !memberships.ContainsKey(mission.TenureClubId ?? mission.ClubId),
                    awardedAt = earned ? (DateTimeOffset?)awardedAt : null,
                    granted = management ? (int?)counts.GetValueOrDefault(mission.Id) : null
                };
            })
        });
    }
}
