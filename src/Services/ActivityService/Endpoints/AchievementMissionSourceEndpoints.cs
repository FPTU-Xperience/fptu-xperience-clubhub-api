using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Endpoints;

internal static class AchievementMissionSourceEndpoints
{
    private const int PageSize = 50;

    internal static void MapAchievementMissionSourceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/internal/achievement-missions").AllowAnonymous().ExcludeFromDescription();
        group.MapPost("/activities", Activities);
        group.MapPost("/attendance", Attendance);
    }

    private static bool Valid(MissionActivityQuery scope) =>
        scope.ClubId >= 0 && !string.IsNullOrWhiteSpace(scope.CampusCode) &&
        scope.SemesterIds is { Length: <= 2 } && scope.ActivityIds is { Length: <= PageSize } &&
        (scope.ClubId > 0 || scope.SemesterIds.Length > 0);

    private static IQueryable<ClubActivity> InScope(ActivityDbContext db, MissionActivityQuery scope)
    {
        var query = db.Activities.AsNoTracking().Where(x => x.ClubId == scope.ClubId &&
            x.Status != ActivityStatuses.Cancelled && x.PublicationStatus != "DRAFT" && x.PublicationStatus != "CANCELLED");
        if (scope.ClubId == 0)
            query = query.Where(x => x.OrganizerCampusCode == scope.CampusCode && x.SemesterId != null && scope.SemesterIds.Contains(x.SemesterId));
        if (scope.ActivityIds.Length > 0) query = query.Where(x => scope.ActivityIds.Contains(x.Id));
        return query;
    }

    private static async Task<IResult> Activities(MissionActivityQuery scope, ActivityDbContext db, HttpContext http,
        IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Unauthorized();
        if (!Valid(scope) || scope.Page is < 1 or > 10000 || scope.Search?.Length > 120) return Results.BadRequest();
        var query = InScope(db, scope);
        if (!string.IsNullOrWhiteSpace(scope.Search)) query = query.Where(x => x.Title.Contains(scope.Search));
        var rows = await query.OrderByDescending(x => x.Id).Skip((scope.Page - 1) * PageSize).Take(PageSize + 1)
            .Select(x => new MissionActivityOption(x.Id, x.Title)).ToArrayAsync(ct);
        return Results.Ok(new MissionActivityPage(rows.Take(PageSize).ToArray(), rows.Length > PageSize));
    }

    internal static IQueryable<ActivityAttendance> VerifiedAttendance(ActivityDbContext db) =>
        db.ActivityAttendances.AsNoTracking().Where(x => x.VerificationStatus == "VERIFIED" &&
            (x.Status == AttendanceStatuses.Present || x.Status == AttendanceStatuses.Late) &&
            (x.SessionId == null || db.Sessions.Any(s => s.Id == x.SessionId && s.ActivityId == x.ActivityId && s.Status != "CANCELLED")));

    private static async Task<IResult> Attendance(MissionAttendanceQuery input, ActivityDbContext db, HttpContext http,
        IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Unauthorized();
        if (input.Scope is null || !Valid(input.Scope) || input.UserIds is not { Length: <= 100 } ||
            input.AfterUserId < 0 || (input.Scope.ClubId == 0 && input.Scope.ActivityIds.Length == 0) ||
            (input.Scope.ClubId > 0 && input.UserIds.Length == 0)) return Results.BadRequest();

        var eligible = InScope(db, input.Scope);
        var query = VerifiedAttendance(db).Where(x => eligible.Any(a => a.Id == x.ActivityId));
        var users = input.UserIds;
        if (users.Length == 0)
            users = await query.Where(x => x.UserId > input.AfterUserId).Select(x => x.UserId).Distinct()
                .OrderBy(x => x).Take(100).ToArrayAsync(ct);
        if (users.Length == 0) return Results.Ok(new MissionAttendancePage([], 0));

        var rows = await query.Where(x => users.Contains(x.UserId))
            .Select(x => new MissionAttendanceRow(x.UserId, x.ActivityId, x.CheckedInAtUtc ?? x.Activity.StartTimeUtc))
            .Distinct().ToArrayAsync(ct);
        return Results.Ok(new MissionAttendancePage(rows, input.UserIds.Length == 0 ? users[^1] : 0));
    }
}
