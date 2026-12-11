using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Endpoints;

public static class StudentSessionSourceEndpoints
{
    public static void MapStudentSessionSourceEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v2/activities/{activityId:int}/sessions", ReadAsync)
            .RequireAuthorization(AuthPolicies.BusinessAccess).WithTags("Student session sources");

    private static async Task<IResult> ReadAsync(int activityId, int? page, int? pageSize, ActivityDbContext db,
        HttpContext http, CurrentUserProfileClient users, ClubExperienceAuthorityClient clubs, IConfiguration configuration, CancellationToken ct)
    {
        var current = page ?? 1; var size = pageSize ?? 20;
        if (current < 1 || size is < 1 or > 100) return ApiOperations.Error(400, "INVALID_PAGING", "Use page >= 1 and pageSize 1..100.");
        var actor = http.User.GetUserId();
        InternalUserProfile? user; StudentClubScope authority;
        try
        {
            user = (await users.GetAsync([actor], ct)).GetValueOrDefault(actor);
            if (user is null || !user.IsActive || user.IsLocked) return Results.Forbid();
            authority = await clubs.StudentScopeAsync(actor, user.CampusCode, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        { return ApiOperations.Error(503, "SOURCE_AUTHORITY_UNAVAILABLE", "Current account or club authority is unavailable."); }
        var activity = await db.Activities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == activityId, ct);
        if (activity is null || activity.PublicationStatus is not ("PUBLISHED" or "CLOSED" or "CANCELLED" or "COMPLETED")) return Results.NotFound();
        var club = authority.Clubs.SingleOrDefault(x => x.ClubId == activity.ClubId);
        var campusActivity = activity.ClubId == 0;
        if (campusActivity ? activity.IsInternal || activity.OrganizerCampusCode != user.CampusCode
            : club is null || (activity.IsInternal ? !club.IsApprovedMember : club.CampusCode != user.CampusCode))
            return Results.NotFound();
        if (!await db.ActivityParticipants.AsNoTracking().AnyAsync(x => x.ActivityId == activityId && x.UserId == actor, ct)) return Results.Forbid();
        if (!campusActivity && (!activity.IsInternal ? club!.CampusCode != user.CampusCode : !club!.IsApprovedMember || !club.JoinedAt.HasValue))
            return Results.Forbid();
        var query = db.Sessions.AsNoTracking().Include(x => x.Activity).Where(x => x.ActivityId == activityId);
        // Older campus sessions support the organizer's manual roster and have no verified source snapshot.
        if (campusActivity) query = query.Where(x => x.ScoringSnapshotJson != "");
        if (activity.IsInternal) query = query.Where(x => x.StartTimeUtc >= club!.JoinedAt!.Value);
        var total = await query.CountAsync(ct);
        var sessions = await query.OrderBy(x => x.StartTimeUtc).ThenBy(x => x.Id)
            .Skip((int)Math.Min((long)(current - 1) * size, int.MaxValue)).Take(size).ToListAsync(ct);
        var ids = sessions.Select(x => x.Id).ToArray();
        var verified = await db.ActivityAttendances.AsNoTracking().Where(x => x.UserId == actor && x.SessionId != null
            && ids.Contains(x.SessionId.Value) && x.VerificationStatus == "VERIFIED").Select(x => x.SessionId!.Value).ToListAsync(ct);
        var now = http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var qrEnabled = AttendanceChallenge.Configured(configuration);
        var availableSessions = await query.Where(x => x.Activity.Status == ActivityStatuses.Scheduled &&
                (x.Activity.PublicationStatus == "PUBLISHED" || x.Activity.PublicationStatus == "CLOSED") && x.Status == "SCHEDULED" && now >= x.StartTimeUtc && now < x.EndTimeUtc
                && now >= x.OpensAt && now < x.ClosesAt && x.ScoringSnapshotJson != ""
                && (x.Mode == "ONLINE" || x.Mode == "ONSITE")
                && !db.ActivityAttendances.Any(a => a.SessionId == x.Id && a.UserId == actor && (a.VerificationStatus == "VERIFIED" || a.VerificationStatus == "REVOKED")))
            .OrderBy(x => x.Id).Select(x => new { x.Id, x.Mode, requiresLocation = campusActivity && x.Mode == "ONSITE", closesAt = x.ClosesAt < x.EndTimeUtc ? x.ClosesAt : x.EndTimeUtc }).ToListAsync(ct);
        var attendanceOpen = qrEnabled && availableSessions.Count != 0;
        var items = new List<object>();
        foreach (var session in sessions)
        {
            ExperienceSourceSnapshot source;
            try { source = ActivitySessionEndpoints.Source(session); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            { return ApiOperations.Error(503, "SOURCE_SNAPSHOT_UNAVAILABLE", "A published session source is unavailable."); }
            if (source.ActivityId != activityId || source.ClubId != activity.ClubId || source.SemesterId != session.SemesterId
                || source.Policy is null || source.Policy.SemesterId != source.SemesterId || source.Policy.ApprovalStatus != "APPROVED"
                || VerifiedExperienceRules.Validate(source.Attributes) is not null)
                return ApiOperations.Error(503, "SOURCE_SNAPSHOT_UNAVAILABLE", "The published session source is inconsistent.");
            var cancelled = activity.Status == ActivityStatuses.Cancelled || activity.PublicationStatus == "CANCELLED" || session.Status == "CANCELLED";
            if (cancelled) source = source with { Status = "CANCELLED" };
            var occurred = now >= session.StartTimeUtc && !cancelled;
            var alreadyVerified = verified.Contains(session.Id);
            items.Add(new
            {
                session.Id,
                session.ActivityId,
                session.SemesterId,
                session.StartTimeUtc,
                session.EndTimeUtc,
                session.Timezone,
                session.Location,
                status = source.Status,
                version = session.Version,
                activityVersion = activity.Version,
                source,
                alreadyVerified,
                attendanceWindow = new { session.Mode, session.OpensAt, session.ClosesAt, requiresLocation = campusActivity && session.Mode == "ONSITE" },
                sourceActions = new
                {
                    canCheckIn = qrEnabled && availableSessions.Any(x => x.Id == session.Id),
                    contribution = occurred ? "REQUIRES_SUBMISSION_VALIDATION" : "UNAVAILABLE",
                    manualAttendance = occurred && session.ManualConfirmationEnabled && !alreadyVerified ? "REQUIRES_SUBMISSION_VALIDATION" : "UNAVAILABLE"
                }
            });
        }
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            activityId,
            items,
            attendanceOpen,
            availableSessions,
            page = current,
            pageSize = size,
            totalItems = total,
            totalPages = (int)Math.Ceiling((decimal)total / size),
            asOf = now,
            scopeVersion = authority.Version
        });
    }
}
