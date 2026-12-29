using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

internal static class CampusActivityRecruitmentEndpoints
{
    private sealed record Position(Guid Id, string Title, string Role, string Responsibility, int Capacity);
    private sealed record Plan(Guid ExpectedVersion, string Title, string Description, string Status, Position[] Positions);
    private sealed record Review(Guid ExpectedVersion, bool Approve, string? Note);

    internal static void MapCampusRecruitmentEndpoints(this RouteGroupBuilder routes)
    {
        var group = routes.MapGroup("/campus/{id:int}/recruitment");
        group.MapGet("", Read);
        group.MapPut("", Save);
        group.MapPost("/positions/{positionId:guid}/join", Apply);
        group.MapPost("/applications/{applicationId:guid}/review", Decide);
    }

    private static bool IsCampusActivity(ClubActivity? activity) => activity is { ClubId: 0, OrganizerCampusCode: not null };
    private static bool IsPublic(ClubActivity activity) => activity.DiscoveryVisibility == "CAMPUS_PUBLIC"
        && activity.PublicationStatus is "PUBLISHED" or "CLOSED" or "COMPLETED";
    private static bool CanOpen(ClubActivity activity, HttpContext http) => IsPublic(activity)
        && activity.PublicationStatus is "PUBLISHED" or "CLOSED" && CampusActivityEndpoints.CanManageDuties(activity, http);
    private static bool IsStudent(HttpContext http) => !http.User.IsInRole(AuthRoles.StudentAffairsAdmin) && !http.User.IsInRole(AuthRoles.Admin)
        && (http.User.IsInRole(AuthRoles.ClubMember) || http.User.IsInRole(AuthRoles.ClubManager) || http.User.IsInRole(AuthRoles.Treasurer));

    private static async Task<(ClubActivity Activity, Scope Scope)> Access(int id, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == id, ct);
        Require(IsCampusActivity(activity), 404, "CAMPUS_ACTIVITY_NOT_FOUND", "Không tìm thấy hoạt động cấp trường.");
        var scope = await CampusActivityEndpoints.OrganizerScope(activity!, db, http, ct);
        Require(scope.Reviewer || IsPublic(activity!), 403, "RECRUITMENT_ACCESS_DENIED", "Hoạt động chưa được công khai.");
        return (activity!, scope);
    }

    private static async Task RequireEditable(ClubActivity activity, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        await db.Entry(activity).ReloadAsync(ct);
        Require(IsCampusActivity(activity) && CampusActivityEndpoints.CanManageDuties(activity, http),
            409, "CAMPUS_RECRUITMENT_LOCKED", "Chỉ chỉnh được đợt tuyển khi hoạt động còn do CTSV quản lý và chưa kết thúc.");
        Require(!await db.Set<ActivityHandover>().AnyAsync(x => x.ActivityId == activity.Id && x.Status == "PENDING", ct),
            409, "HANDOVER_PENDING", "Hãy đợi CLB phản hồi đề nghị bàn giao trước khi chỉnh đợt tuyển.");
    }

    private static Position[] Positions(CampusActivityRecruitment? post) => post is null ? [] : JsonSerializer.Deserialize<Position[]>(post.PositionsJson) ?? [];

    private static IQueryable<CampusActivityRecruitmentApplication> Applications(ActivityDbContext db, int id) =>
        db.Set<CampusActivityRecruitmentApplication>().Where(x => x.ActivityId == id);

    private static IQueryable<CampusActivityRecruitmentApplication> Filled(ActivityDbContext db, int id) =>
        Filled(db, Applications(db, id));

    private static IQueryable<CampusActivityRecruitmentApplication> Filled(ActivityDbContext db, IQueryable<CampusActivityRecruitmentApplication> applications) =>
        from application in applications
        join duty in db.Set<CampusActivityDuty>() on application.DutyId equals (Guid?)duty.Id
        where application.Status == "APPROVED" && application.UserId == duty.UserId
        select application;

    internal static async Task<int[]> OpenActivityIds(IQueryable<ClubActivity> visible, ActivityDbContext db,
        DateTimeOffset now, CancellationToken ct)
    {
        var open = from activity in visible
                   join post in db.Set<CampusActivityRecruitment>().AsNoTracking() on activity.Id equals post.ActivityId
                   where activity.ClubId == 0 && activity.DiscoveryVisibility == "CAMPUS_PUBLIC"
                       && (activity.PublicationStatus == "PUBLISHED" || activity.PublicationStatus == "CLOSED")
                       && activity.Status == ActivityStatuses.Scheduled
                       && activity.EndTimeUtc > now && post.Status == "OPEN"
                   select post;
        var posts = await open.ToListAsync(ct);
        if (posts.Count == 0) return [];
        var filled = (await Filled(db, db.Set<CampusActivityRecruitmentApplication>())
            .Where(x => open.Any(post => post.ActivityId == x.ActivityId))
            .Select(x => new { x.ActivityId, x.PositionId }).ToListAsync(ct)).ToLookup(x => (x.ActivityId, x.PositionId));
        return posts.Where(post => Positions(post).Any(position => filled[(post.ActivityId, position.Id)].Count() < position.Capacity))
            .Select(post => post.ActivityId).ToArray();
    }

    private static async Task<IResult> Read(int id, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Access(id, db, http, ct);
        var post = await db.Set<CampusActivityRecruitment>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == id, ct);
        if (!scope.Reviewer && post?.Status == "DRAFT") post = null;
        var applications = post is null ? [] : await Applications(db, id).AsNoTracking()
            .Where(x => scope.Reviewer || x.UserId == scope.Account.Id).OrderBy(x => x.Id).ToListAsync(ct);
        var duties = await db.Set<CampusActivityDuty>().AsNoTracking().Where(x => x.ActivityId == id && x.UserId == scope.Account.Id)
            .Select(x => new { x.Id, x.Role, x.Responsibility, x.ConfirmedAtUtc }).ToListAsync(ct);
        var filled = post is null ? [] : await Filled(db, id).AsNoTracking().Select(x => x.PositionId).ToArrayAsync(ct);
        var canManage = scope.Reviewer && CampusActivityEndpoints.CanManageDuties(activity, http)
            && !await db.Set<ActivityHandover>().AnyAsync(x => x.ActivityId == id && x.Status == "PENDING", ct);
        return Results.Ok(new
        {
            title = post?.Title, description = post?.Description, version = post?.Version ?? Guid.Empty,
            status = post?.Status ?? "DRAFT", canManage, canOpen = canManage && CanOpen(activity, http),
            canApply = IsStudent(http) && post?.Status == "OPEN" && CanOpen(activity, http),
            positions = Positions(post).Select(p => new { p.Id, p.Title, p.Role, p.Responsibility, p.Capacity, filled = filled.Count(x => x == p.Id) }),
            applications = applications.Select(x => new { x.Id, x.PositionId, x.UserId, x.DisplayName, x.Status, x.DecisionNote, x.Version, x.AppliedAtUtc }),
            duties
        });
    }

    private static async Task<IResult> Save(int id, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Access(id, db, http, ct);
        Require(scope.Reviewer, 403, "RECRUITMENT_MANAGEMENT_REQUIRED", "Chỉ CTSV phụ trách cơ sở được chỉnh đợt tuyển.");
        var input = await Body<Plan>(http, ct);
        var title = input.Title?.Trim();
        var description = input.Description?.Trim();
        Require(title is { Length: > 0 and <= 200 } && description is { Length: > 0 and <= 2000 }
            && input.Status is "DRAFT" or "OPEN" or "CLOSED" && input.Positions is { Length: > 0 and <= 20 }
            && input.Positions.All(p => p is not null && p.Id != Guid.Empty && p.Title?.Trim().Length is > 0 and <= 100
                && p.Role is "HOST" or "STAFF" && p.Capacity is >= 1 and <= 500 && p.Responsibility?.Trim().Length is > 0 and <= 500)
            && input.Positions.Select(p => p.Id).Distinct().Count() == input.Positions.Length,
            400, "INVALID_CAMPUS_RECRUITMENT", "Nhập tiêu đề, mô tả và từ 1 đến 20 vị trí có nhiệm vụ và số chỗ hợp lệ.");
        var positions = input.Positions.Select(p => p with { Title = p.Title.Trim(), Responsibility = p.Responsibility.Trim() }).ToArray();
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await RequireEditable(activity, db, http, ct);
            Require(input.Status != "OPEN" || CanOpen(activity, http), 409, "ACTIVITY_NOT_PUBLIC", "Công khai hoạt động trước khi đăng tuyển.");
            var post = await db.Set<CampusActivityRecruitment>().SingleOrDefaultAsync(x => x.ActivityId == id, ct);
            Require((post?.Version ?? Guid.Empty) == input.ExpectedVersion, 409, "STALE_RECRUITMENT", "Tải lại đợt tuyển để lấy nội dung mới nhất.");
            Require(input.Status != "DRAFT" || post is null || post.Status == "DRAFT", 409,
                "RECRUITMENT_ALREADY_PUBLISHED", "Hãy đóng đợt tuyển đã đăng nếu bạn muốn tạm ngừng nhận ứng tuyển.");
            var used = await Applications(db, id).Select(x => x.PositionId).Distinct().ToListAsync(ct);
            var filled = await Filled(db, id).Select(x => x.PositionId).ToListAsync(ct);
            Require(Positions(post).Where(old => used.Contains(old.Id)).All(old => positions.Any(p => p.Id == old.Id && p.Role == old.Role))
                && positions.All(p => p.Capacity >= filled.Count(x => x == p.Id)), 409, "RECRUITMENT_POSITION_IN_USE",
                "Giữ nguyên vai trò của vị trí đã có đơn và giữ đủ chỗ cho sinh viên đã được phân công.");
            if (post is null)
            {
                post = new CampusActivityRecruitment { ActivityId = id };
                db.Add(post);
            }
            post.Title = title!;
            post.Description = description!;
            post.Status = input.Status;
            post.PositionsJson = JsonSerializer.Serialize(positions);
            post.Version = Guid.NewGuid();
            return Results.Ok(new { post.Version, post.Status });
        }, ct);
    }

    private static async Task<IResult> Apply(int id, Guid positionId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Access(id, db, http, ct);
        Require(IsStudent(http), 403, "STUDENT_REQUIRED", "Chỉ sinh viên của cơ sở mới có thể ứng tuyển.");
        // The operation payload includes the position so two different applications never share a receipt.
        return await ApiOperations.ExecuteAsync(http, db, new { positionId }, async () =>
        {
            await db.Entry(activity).ReloadAsync(ct);
            var post = await db.Set<CampusActivityRecruitment>().SingleOrDefaultAsync(x => x.ActivityId == id, ct);
            Require(IsCampusActivity(activity) && CanOpen(activity, http) && post?.Status == "OPEN",
                409, "RECRUITMENT_CLOSED", "Đợt tuyển hiện đã ngừng nhận ứng tuyển.");
            var position = Positions(post).FirstOrDefault(x => x.Id == positionId);
            Require(position is not null, 404, "POSITION_NOT_FOUND", "Không tìm thấy vị trí ứng tuyển.");
            Require(!await Applications(db, id).AnyAsync(x => x.PositionId == positionId && x.UserId == scope.Account.Id, ct),
                409, "RECRUITMENT_ALREADY_APPLIED", "Bạn đã gửi đơn cho vị trí này.");
            Require(await Filled(db, id).CountAsync(x => x.PositionId == positionId, ct) < position!.Capacity,
                409, "POSITION_FULL", "Vị trí này đã tuyển đủ người.");
            var application = new CampusActivityRecruitmentApplication
            {
                Id = Guid.NewGuid(), ActivityId = id, PositionId = positionId, UserId = scope.Account.Id,
                DisplayName = scope.Account.DisplayName, Version = Guid.NewGuid(), AppliedAtUtc = Now(http)
            };
            db.Add(application);
            return Results.Ok(new { application.Id, application.Status });
        }, ct);
    }

    private static async Task<IResult> Decide(int id, Guid applicationId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Access(id, db, http, ct);
        Require(scope.Reviewer, 403, "RECRUITMENT_MANAGEMENT_REQUIRED", "Chỉ CTSV phụ trách cơ sở được xét đơn.");
        var input = await Body<Review>(http, ct);
        var note = input.Note?.Trim();
        Require(note is null or { Length: <= 500 }, 400, "INVALID_REVIEW_NOTE", "Ghi chú xét đơn được nhập tối đa 500 ký tự.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await RequireEditable(activity, db, http, ct);
            var application = await Applications(db, id).SingleOrDefaultAsync(x => x.Id == applicationId, ct);
            Require(application is not null, 404, "RECRUITMENT_APPLICATION_NOT_FOUND", "Không tìm thấy đơn ứng tuyển.");
            Require(application!.Status == "PENDING" && application.Version == input.ExpectedVersion, 409,
                "RECRUITMENT_APPLICATION_STALE", "Đơn đã thay đổi. Tải lại để xem trạng thái mới nhất.");
            if (input.Approve)
            {
                var post = await db.Set<CampusActivityRecruitment>().AsNoTracking().SingleAsync(x => x.ActivityId == id, ct);
                var position = Positions(post).Single(x => x.Id == application.PositionId);
                Require(await Filled(db, id).CountAsync(x => x.PositionId == position.Id, ct) < position.Capacity,
                    409, "POSITION_FULL", "Vị trí này đã tuyển đủ người.");
                var candidate = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>()
                    .GetAsync([application.UserId], ct)).GetValueOrDefault(application.UserId);
                Require(candidate is { IsActive: true, IsLocked: false } && candidate.CampusCode == activity.OrganizerCampusCode
                    && candidate.DisplayName.Length is > 0 and <= 200, 409, "DUTY_STUDENT_UNAVAILABLE", "Tài khoản sinh viên không còn đủ điều kiện phân công.");
                var duty = await CampusActivityEndpoints.SaveDutyAssignment(activity, null, null, application.UserId,
                    position.Role, candidate!.DisplayName, position.Responsibility, scope.Account.Id, http, db, ct);
                application.DutyId = duty.Id;
            }
            application.Status = input.Approve ? "APPROVED" : "REJECTED";
            application.DecisionNote = note;
            application.Version = Guid.NewGuid();
            application.DecidedBy = scope.Account.Id;
            application.DecidedAtUtc = Now(http);
            return Results.Ok(new { application.Id, application.Status });
        }, ct);
    }
}
