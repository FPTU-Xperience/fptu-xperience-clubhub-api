using System.Linq.Expressions;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Endpoints;

public static class StudentActivityEndpoints
{
    public static void MapStudentActivityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/activities/feed", FeedAsync).RequireAuthorization(AuthPolicies.BusinessAccess).WithTags("Student activities");
        app.MapGet("/api/activities/recruitment-directory", RecruitmentDirectoryAsync)
            .RequireAuthorization(AuthPolicies.BusinessAccess).WithTags("Student activities");
        app.MapGet("/api/v2/activities/{activityId:int}", DetailAsync).RequireAuthorization(AuthPolicies.BusinessAccess).WithTags("Student activities");
        app.MapPost("/api/internal/experience/student/candidates", async (StudentCandidateQuery request, ActivityDbContext db,
            HttpContext http, CurrentUserProfileClient users, ClubExperienceAuthorityClient clubs, IConfiguration config, CancellationToken ct) =>
        {
            if (!VerifiedExperienceRules.InternalRequest(http, config)) return Results.Forbid();
            if (request.UserId <= 0 || request.ActivityIds is { Count: > 100 }
                || request.ActivityIds?.Any(x => x <= 0) == true || request.SessionIds is { Count: 0 or > 100 }
                || request.SessionIds?.Any(x => x <= 0) == true) return Results.BadRequest();
            return await ReadAsync(request.UserId, null, null, null, request.SemesterId, request.Page, request.PageSize,
                db, http, users, clubs, ct, candidates: true, activityIds: request.ActivityIds, includeRegistered: request.IncludeRegistered,
                sessionIds: request.SessionIds, includeCampusActivities: request.IncludeCampusActivities);
        }).AllowAnonymous().ExcludeFromDescription();
        app.MapPost("/api/internal/experience/student/counters", CountersAsync).AllowAnonymous().ExcludeFromDescription();
        app.MapPost("/api/internal/experience/student/source-status", SourceStatusAsync).AllowAnonymous().ExcludeFromDescription();
    }

    private static Task<IResult> FeedAsync(int? clubId, string? search, string? status, string? semesterId,
        int? page, int? pageSize, ActivityDbContext db, HttpContext http, CurrentUserProfileClient users,
        ClubExperienceAuthorityClient clubs, CancellationToken ct)
        => ReadAsync(http.User.GetUserId(), clubId, search, status, semesterId, page ?? 1, pageSize ?? 50,
            db, http, users, clubs, ct);

    private static Task<IResult> DetailAsync(int activityId, ActivityDbContext db, HttpContext http,
        CurrentUserProfileClient users, ClubExperienceAuthorityClient clubs, CancellationToken ct)
        => ReadAsync(http.User.GetUserId(), null, null, null, null, 1, 1, db, http, users, clubs, ct, detailId: activityId);

    private static Task<IResult> RecruitmentDirectoryAsync(int? page, int? pageSize, ActivityDbContext db, HttpContext http,
        CurrentUserProfileClient users, ClubExperienceAuthorityClient clubs, CancellationToken ct)
        => ReadAsync(http.User.GetUserId(), null, null, null, null, page ?? 1, pageSize ?? 50,
            db, http, users, clubs, ct, recruitmentOnly: true);

    private static async Task<IResult> ReadAsync(int userId, int? clubId, string? search, string? status, string? semesterId,
        int page, int size, ActivityDbContext db, HttpContext http, CurrentUserProfileClient users,
        ClubExperienceAuthorityClient clubs, CancellationToken ct, bool candidates = false,
        int? detailId = null, IReadOnlyList<int>? activityIds = null, bool includeRegistered = false,
        IReadOnlyList<int>? sessionIds = null, bool includeCampusActivities = false, bool recruitmentOnly = false)
    {
        if (page < 1 || size is < 1 or > 100 || clubId is <= 0 || search?.Length > 200 || semesterId?.Length > 40)
            return ApiOperations.Error(400, "INVALID_DISCOVERY_QUERY", "Check filters and pagination.");
        var state = status?.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(state) && state is not ("UPCOMING" or "LIVE"))
            return ApiOperations.Error(400, "INVALID_ACTIVITY_STATUS", "The actionable feed supports UPCOMING and LIVE.");
        InternalUserProfile? user; StudentClubScope authority;
        try
        {
            user = (await users.GetAsync([userId], ct)).GetValueOrDefault(userId);
            if (user is null || !user.IsActive || user.IsLocked) return Results.Forbid();
            authority = await clubs.StudentScopeAsync(userId, user.CampusCode, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        { return ApiOperations.Error(503, "DISCOVERY_AUTHORITY_UNAVAILABLE", "Account or club visibility authority is unavailable."); }
        var now = http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var campusIds = authority.Clubs.Where(x => x.CampusCode == user.CampusCode).Select(x => x.ClubId).ToArray();
        var memberIds = authority.Clubs.Where(x => x.IsApprovedMember).Select(x => x.ClubId).ToArray();
        // Application executions own their publication flag. Older records have
        // no execution: preserve published discovery and member-only legacy reads.
        // Legacy registration follows the existing write contract; recommendation/XP candidates stay excluded.
        var query = db.Activities.AsNoTracking().Where(x =>
            (db.Set<ActivityExecution>().Any(e => e.ActivityId == x.Id && e.IsPublished)
                || !db.Set<ActivityExecution>().Any(e => e.ActivityId == x.Id)
                    && (x.PublicationStatus == "PUBLISHED" || x.PublicationStatus == "CLOSED"
                        || detailId.HasValue && x.PublicationStatus == "COMPLETED"
                            && (memberIds.Contains(x.ClubId) || x.ClubId == 0 && x.OrganizerCampusCode == user.CampusCode)
                        || !candidates && x.PublicationStatus == "LEGACY"))
            && (x.ClubId == 0 && (!candidates || includeCampusActivities) && !x.IsInternal && x.OrganizerCampusCode != null && x.OrganizerCampusCode == user.CampusCode
                || x.IsInternal && memberIds.Contains(x.ClubId) || !x.IsInternal && campusIds.Contains(x.ClubId)));
        if (detailId.HasValue) query = query.Where(x => x.Id == detailId);
        else query = query.Where(x => x.Status != ActivityStatuses.Cancelled && x.Status != ActivityStatuses.Completed
            && (x.Status == ActivityStatuses.Postponed && db.ActivityParticipants.Any(p => p.ActivityId == x.Id && p.UserId == userId)
                || x.Status == ActivityStatuses.Scheduled && (candidates
                ? db.Sessions.Any(s => s.ActivityId == x.Id && s.Status == "SCHEDULED" && s.EndTimeUtc > now)
                    || !db.Sessions.Any(s => s.ActivityId == x.Id) && x.EndTimeUtc > now
                : x.EndTimeUtc > now || db.Sessions.Any(s => s.ActivityId == x.Id && s.Status != "CANCELLED"
                    && (s.EndTimeUtc > now || s.ClosesAt > now)))));
        if (clubId.HasValue) query = query.Where(x => x.ClubId == clubId);
        if (!string.IsNullOrWhiteSpace(semesterId)) query = query.Where(x => x.SemesterId == semesterId);
        if (sessionIds is not null) query = query.Where(x => db.Sessions.Any(s => s.ActivityId == x.Id
            && sessionIds.Contains(s.Id) && s.Status == "SCHEDULED" && s.StartTimeUtc > now));
        if (recruitmentOnly)
        {
            if (!http.User.IsInRole(AuthRoles.ClubMember) && !http.User.IsInRole(AuthRoles.ClubManager)
                && !http.User.IsInRole(AuthRoles.Treasurer)) return Results.Forbid();

            try
            {
                var openIds = await OpenRecruitmentIds(query, campusIds, memberIds, user.CampusCode, now, db, http, ct);
                var campusOpenIds = await CampusActivityRecruitmentEndpoints.OpenActivityIds(query, db, now, ct);
                var eligibleIds = openIds.Concat(campusOpenIds).ToArray();
                query = query.Where(x => eligibleIds.Contains(x.Id));
            }
            catch (HttpRequestException)
            {
                return ApiOperations.Error(503, "RECRUITMENT_AUTHORITY_UNAVAILABLE", "The semester catalog is unavailable.");
            }
        }
        var timed = query.Select(x => new
        {
            Activity = x,
            Start = candidates ? db.Sessions.Where(s => s.ActivityId == x.Id && s.Status == "SCHEDULED" && s.EndTimeUtc > now
                && (sessionIds == null || sessionIds.Contains(s.Id)))
                .OrderBy(s => s.StartTimeUtc).Select(s => (DateTimeOffset?)s.StartTimeUtc).FirstOrDefault() ?? x.StartTimeUtc
                : x.StartTimeUtc
        });
        if (state == "UPCOMING") timed = timed.Where(x => x.Start > now);
        if (state == "LIVE") timed = timed.Where(x => x.Start <= now);
        if (candidates)
        {
            query = timed.Where(x => x.Start > now || includeRegistered && x.Activity.Status == ActivityStatuses.Postponed)
                .Select(x => x.Activity).Where(x => includeRegistered && db.ActivityParticipants.Any(p => p.ActivityId == x.Id && p.UserId == userId)
                    || x.Status == ActivityStatuses.Scheduled && x.PublicationStatus == "PUBLISHED" && x.StartTimeUtc > now
                        && x.RegistrationOpensAt <= now && x.RegistrationClosesAt > now);
            query = query.Where(Eligibility(authority, campusIds, includeCampusActivities ? user.CampusCode : null));
            timed = query.Select(x => new
            {
                Activity = x,
                Start = db.Sessions.Where(s => s.ActivityId == x.Id && s.Status == "SCHEDULED" && s.EndTimeUtc > now
                    && (sessionIds == null || sessionIds.Contains(s.Id)))
                    .OrderBy(s => s.StartTimeUtc).Select(s => (DateTimeOffset?)s.StartTimeUtc).FirstOrDefault() ?? x.StartTimeUtc
            });
            if (activityIds is not null) timed = timed.Where(x => activityIds.Contains(x.Activity.Id));
        }
        var orderedActivities = timed.OrderBy(x => x.Start).ThenBy(x => x.Activity.Id).Select(x => x.Activity);
        var skip = (int)Math.Min((long)(page - 1) * size, int.MaxValue);
        var searchFiltered = !string.IsNullOrWhiteSpace(search)
            ? (await orderedActivities.ToListAsync(ct))
                .Where(x => VietnameseTextSearch.ContainsIgnoreDiacritics(x.Title, search)
                    || VietnameseTextSearch.ContainsIgnoreDiacritics(x.Description, search))
                .ToList()
            : null;
        var total = searchFiltered?.Count ?? await timed.CountAsync(ct);
        var rows = searchFiltered is not null
            ? searchFiltered.Skip(skip).Take(size).ToList()
            : await orderedActivities.Skip(skip).Take(size).ToListAsync(ct);
        var ids = rows.Select(x => x.Id).ToArray();
        var sessions = await db.Sessions.AsNoTracking().Where(x => ids.Contains(x.ActivityId)
            && (candidates ? x.Status == "SCHEDULED" && x.EndTimeUtc > now
                : x.Status != "CANCELLED" && (x.EndTimeUtc > now || x.ClosesAt > now))
            && (sessionIds == null || sessionIds.Contains(x.Id)))
            .OrderBy(x => x.StartTimeUtc).ThenBy(x => x.Id).ToListAsync(ct);
        var registered = await db.ActivityParticipants.AsNoTracking().Where(x => x.UserId == userId && ids.Contains(x.ActivityId))
            .Select(x => x.ActivityId).ToListAsync(ct);
        var registrationVersions = await db.ActivityParticipants.AsNoTracking().Where(x => x.UserId == userId && ids.Contains(x.ActivityId)).ToDictionaryAsync(x => x.ActivityId, x => x.Version, ct);
        var attendanceActivities = await db.ActivityAttendances.AsNoTracking().Where(x => x.UserId == userId && ids.Contains(x.ActivityId)).Select(x => x.ActivityId).Distinct().ToListAsync(ct);
        var checkedIn = await db.ActivityAttendances.AsNoTracking().Where(x => x.UserId == userId
            && x.VerificationStatus == "VERIFIED" && ids.Contains(x.ActivityId)).Select(x => x.SessionId).ToListAsync(ct);
        var metadata = authority.Clubs.ToDictionary(x => x.ClubId);
        var sessionsByActivity = sessions.ToLookup(s => s.ActivityId);
        var items = rows.Select(a =>
        {
            var activitySessions = sessionsByActivity[a.Id];
            var session = activitySessions.FirstOrDefault(s => s.Status == "SCHEDULED" && s.EndTimeUtc > now);
            var club = metadata.GetValueOrDefault(a.ClubId);
            var eligible = club is null ? a.ClubId == 0 && a.OrganizerCampusCode == user.CampusCode
                : !a.IsInternal ? club.CampusCode == user.CampusCode : club.IsApprovedMember && club.JoinedAt <= a.StartTimeUtc;
            var isRegistered = registered.Contains(a.Id);
            var blockers = new List<string>();
            if (ActivityRegistrationRules.WindowBlocker(a, now) is { } windowBlocker) blockers.Add(windowBlocker);
            if (!eligible)
                blockers.Add(a.IsInternal
                    ? club?.IsApprovedMember == true ? "MEMBERSHIP_STARTED_TOO_LATE" : "APPROVED_MEMBERSHIP_REQUIRED"
                    : club is not null || a.ClubId == 0 ? "CAMPUS_MISMATCH" : "REGISTRATION_ELIGIBILITY_UNCONFIRMED");
            var canRegister = !isRegistered && blockers.Count == 0;
            var start = candidates ? session?.StartTimeUtc ?? a.StartTimeUtc : a.StartTimeUtc;
            var end = candidates ? session?.EndTimeUtc ?? a.EndTimeUtc : a.EndTimeUtc;
            var timeline = candidates ? null : ActivityTimelineReadFilter.Resolve(a.Status, start, end, activitySessions, now);
            var action = canRegister ? "REGISTER" : a.Status == ActivityStatuses.Scheduled && eligible && registered.Contains(a.Id) && session is not null
                && session.OpensAt <= now && session.ClosesAt >= now && !checkedIn.Contains(session.Id) ? "CHECK_IN" : "VIEW";
            var weights = JsonSerializer.Deserialize<List<PillarWeight>>(a.PillarWeightsJson, ActivitySessionEndpoints.JsonOptions) ?? [];
            return new StudentActivityItem(a.Id, a.ClubId, club?.ClubCode ?? "", club?.ClubName ?? a.ClubName, a.Title, a.Description,
                a.CoverImageUrl, start, end, candidates ? session?.Location ?? a.Location : a.Location,
                a.Status == ActivityStatuses.Postponed ? "POSTPONED" : timeline?.Status ?? (end <= now ? "COMPLETED" : start > now ? "UPCOMING" : "LIVE"),
                action, canRegister, eligible, a.SemesterId, session?.Id, a.Version, session?.Version, a.PolicyVersion,
                weights)
            {
                DiscoveryTags = DiscoveryTags.ForActivity(a.TagSelectionJson, weights, a.ClubId, club?.ClubName ?? a.ClubName),
                NextSessionStartTimeUtc = timeline?.NextSessionStartTimeUtc,
                IsInternal = a.IsInternal,
                OrganizerCampusCode = a.OrganizerCampusCode,
                IsRegistered = isRegistered,
                RegistrationBlockers = blockers,
                RegistrationOpensAt = a.RegistrationOpensAt,
                RegistrationClosesAt = a.RegistrationClosesAt,
                RegistrationVersion = registrationVersions.TryGetValue(a.Id, out var registrationVersion) ? registrationVersion : null,
                CanCancelRegistration = registered.Contains(a.Id) && (a.Status == ActivityStatuses.Postponed || a.Status == ActivityStatuses.Scheduled && a.StartTimeUtc > now) && !attendanceActivities.Contains(a.Id),
                // No required/optional flag exists yet. Treat every published session as
                // required conservatively; never invent an attendable aggregate interval.
                RecommendationSource = candidates && a.Status == ActivityStatuses.Scheduled && a.RegistrationClosesAt.HasValue ? new(a.RegistrationClosesAt.Value,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{a.Version}:" +
                        string.Join("|", activitySessions.Select(s => $"{s.Id}:{s.Version}"))))),
                    activitySessions.Select(s => new RecommendationSession(s.Id,
                        s.StartTimeUtc, s.EndTimeUtc, true)).ToArray())
                { OrganizerCampusCode = a.ClubId == 0 ? a.OrganizerCampusCode : null } : null
            };
        }).ToArray();
        if (detailId.HasValue) return items.Length == 0 ? Results.NotFound() : Results.Ok(items[0]);
        return Results.Ok(new StudentActivityPage(items, page, size, total, (int)Math.Ceiling((decimal)total / size), now, authority.Version));
    }

    private static async Task<int[]> OpenRecruitmentIds(IQueryable<ClubActivity> visible, int[] campusIds, int[] memberIds,
        string campusCode, DateTimeOffset now, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var assignments = db.Set<ActivityStaffAssignment>().Where(x => x.Status != "REMOVED");
        var vacancies = await (
            from activity in visible
            join execution in db.Set<ActivityExecution>() on activity.Id equals execution.ActivityId
            join application in db.Set<ActivityApplication>() on execution.ApplicationId equals application.Id
            join recruitment in db.Set<ActivityRecruitment>() on activity.Id equals recruitment.ActivityId
            join position in db.Set<ActivityRecruitmentPosition>() on recruitment.Id equals position.RecruitmentId
            join action in db.Set<ActivityActionRule>() on position.ActionRuleId equals action.Id
            where campusIds.Contains(activity.ClubId) && execution.IsPublished && application.Status == "APPROVED"
                && application.CampusCode == campusCode && activity.Status == ActivityStatuses.Scheduled && activity.EndTimeUtc > now
                && recruitment.Status == "OPEN" && (recruitment.Visibility == "PUBLIC" || memberIds.Contains(activity.ClubId))
                && (recruitment.Eligibility == "SCHOOL_STUDENTS" || memberIds.Contains(activity.ClubId))
                && !position.IsArchived && assignments.Count(x => x.PositionId == position.Id) < position.Capacity
            select new
            {
                activity.Id, activity.StartTimeUtc, activity.EndTimeUtc, application.SemesterId, action.DefinitionJson,
                assigned = assignments.Count(x => x.ActionRuleId == action.Id)
            }).Distinct().ToArrayAsync(ct);

        var ids = new HashSet<int>();
        foreach (var semester in vacancies.GroupBy(x => x.SemesterId))
        {
            var calendar = await http.RequestServices.GetRequiredService<SemesterCatalogClient>().ResolveAsync(semester.Key, http, ct);
            if (calendar is not { IsActive: true, StartDate: { } start, EndDate: { } end }) continue;
            foreach (var vacancy in semester)
            {
                if (vacancy.StartTimeUtc >= start && vacancy.EndTimeUtc < end.AddDays(1)
                    && JsonSerializer.Deserialize<ActivityActionInput>(vacancy.DefinitionJson, ActivityActionHelpers.Json)?.ExpectedPeople > vacancy.assigned)
                    ids.Add(vacancy.Id);
            }
        }
        return ids.ToArray();
    }

    private static Expression<Func<ClubActivity, bool>> Eligibility(StudentClubScope scope, int[] campusIds, string? organizerCampus)
    {
        var p = Expression.Parameter(typeof(ClubActivity), "activity");
        var audience = Expression.Property(p, nameof(ClubActivity.IsInternal));
        var clubId = Expression.Property(p, nameof(ClubActivity.ClubId));
        Expression publicScope = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(int)], Expression.Constant(campusIds), clubId);
        if (organizerCampus is not null)
            publicScope = Expression.OrElse(publicScope, Expression.AndAlso(Expression.Equal(clubId, Expression.Constant(0)),
                Expression.Equal(Expression.Property(p, nameof(ClubActivity.OrganizerCampusCode)), Expression.Constant(organizerCampus))));
        Expression predicate = Expression.AndAlso(Expression.Not(audience), publicScope);
        foreach (var member in scope.Clubs.Where(x => x.IsApprovedMember && x.JoinedAt.HasValue))
        {
            var joined = Expression.AndAlso(Expression.Equal(clubId, Expression.Constant(member.ClubId)),
                Expression.GreaterThanOrEqual(Expression.Property(p, nameof(ClubActivity.StartTimeUtc)), Expression.Constant(member.JoinedAt!.Value)));
            predicate = Expression.OrElse(predicate, Expression.AndAlso(audience, joined));
        }
        return Expression.Lambda<Func<ClubActivity, bool>>(predicate, p);
    }

    private static async Task<IResult> SourceStatusAsync(StudentSourceStatusQuery request, ActivityDbContext db,
        HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        if (request.Sources is not { Count: > 0 and <= 100 } || request.Sources.Any(x => x is null || x.ActivityId <= 0 || x.SessionId <= 0))
            return Results.BadRequest();
        var sessionIds = request.Sources.Select(x => x.SessionId).Distinct().ToArray();
        var available = await db.Sessions.AsNoTracking().Where(x => sessionIds.Contains(x.Id) && x.Status != "CANCELLED"
            && x.Activity.Status != ActivityStatuses.Cancelled && x.Activity.PublicationStatus != "CANCELLED"
            && x.Activity.PublicationStatus != "DRAFT")
            .Select(x => new StudentSourceReference(x.ActivityId, x.Id)).ToListAsync(ct);
        var requested = request.Sources.ToHashSet();
        return Results.Ok(new StudentSourceStatus(available.Where(requested.Contains).ToArray(), DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> CountersAsync(StudentCounterQuery request, ActivityDbContext db,
        HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        if (request.UserId <= 0 || request.Scope is not ("PERIOD" or "CUMULATIVE")
            || request.Scope == "PERIOD" && string.IsNullOrWhiteSpace(request.SemesterId)) return Results.BadRequest();
        var query = db.ActivityAttendances.AsNoTracking().Where(x => x.UserId == request.UserId && x.SessionId != null
            && x.VerificationStatus == "VERIFIED" && (x.Status == AttendanceStatuses.Present || x.Status == AttendanceStatuses.Late)
            && x.Activity.Status != ActivityStatuses.Cancelled
            && db.Sessions.Any(s => s.Id == x.SessionId && s.Status != "CANCELLED"));
        if (request.Scope == "PERIOD") query = query.Where(x => db.Sessions.Any(s => s.Id == x.SessionId && s.SemesterId == request.SemesterId));
        var rows = await query.OrderBy(x => x.Id).Select(x => new { x.Id, x.SessionId, x.Version, ActivityVersion = x.Activity.Version }).ToListAsync(ct);
        var count = rows.Select(x => x.SessionId).Distinct().Count();
        var fingerprint = $"{request.UserId}:{request.Scope}:{request.SemesterId}:" + string.Join("|", rows.Select(x => $"{x.Id}:{x.SessionId}:{x.Version}:{x.ActivityVersion}"));
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)));
        return Results.Ok(new StudentCounters(request.UserId, count, null, DateTimeOffset.UtcNow, version));
    }
}

