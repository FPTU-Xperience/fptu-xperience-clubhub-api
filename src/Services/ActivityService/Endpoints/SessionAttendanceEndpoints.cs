using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Infrastructure;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityEndpointHelpers;

namespace ActivityService.Endpoints;

internal static class SessionAttendanceEndpoints
{
    private static IResult InvalidCode() => ApiOperations.Error(400, "INVALID_ATTENDANCE_CHALLENGE", "The QR is invalid, expired or belongs to another session.");
    private static IResult UsedCode() => ApiOperations.Error(409, "ATTENDANCE_CODE_USED", "This one-time attendance code was already used.");
    private static IResult NotRegistered() => ApiOperations.Error(409, "REGISTRATION_REQUIRED", "Register before attending this activity.");
    private static IResult Closed() => ApiOperations.Error(409, "ATTENDANCE_CLOSED", "The attendance window is closed.");
    private static IResult Unconfigured() => ApiOperations.Error(503, "ATTENDANCE_UNCONFIGURED", "Attendance signing key is unavailable.");

    internal static bool IsOpen(ActivitySession session, DateTimeOffset now) =>
        session.Status == "SCHEDULED" && session.Activity.Status == ActivityStatuses.Scheduled
        && session.Activity.PublicationStatus is "PUBLISHED" or "CLOSED"
        && now >= session.StartTimeUtc && now < session.EndTimeUtc && now >= session.OpensAt && now < session.ClosesAt;

    internal static bool IsConfigured(ActivitySession session) => session.Mode switch
    {
        "ONLINE" => !string.IsNullOrEmpty(session.ScoringSnapshotJson),
        "ONSITE" => !string.IsNullOrEmpty(session.ScoringSnapshotJson) && session.Latitude.HasValue
            && session.Longitude.HasValue && session.RadiusMeters is > 0,
        _ => false
    };

    private static async Task<bool> CanRedeemAsync(ClubActivity activity, HttpContext http, ClubAccessClient access, CancellationToken ct)
    {
        if (!await CanManageClubOrReviewAllAsync(activity.ClubId, http.User, access, http, ct, true)) return false;
        if (activity.ClubId != 0) return true;
        var actor = http.User.GetUserId();
        var profile = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actor], ct)).GetValueOrDefault(actor);
        return profile is { IsActive: true, IsLocked: false } && activity.OrganizerCampusCode is not null
            && profile.CampusCode == activity.OrganizerCampusCode;
    }

    internal static async Task<IResult> IssueCodeAsync(int activityId, int sessionId, PersonalAttendanceCodeRequest request,
        ActivityDbContext db, HttpContext http, [FromServices] ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var session = await db.Sessions.AsNoTracking().Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == sessionId && x.ActivityId == activityId, ct);
        if (session is null) return Results.NotFound();
        if (!IsOpen(session, ActivitySessionEndpoints.Now(http))) return Closed();
        if (!AttendanceChallenge.Configured(configuration)) return Unconfigured();
        if (!IsConfigured(session)) return ApiOperations.Error(409, "QR_NOT_CONFIGURED", "This session is configured for manual attendance.");
        var actor = http.User.GetUserId();
        if (!await db.ActivityParticipants.AnyAsync(x => x.ActivityId == activityId && x.UserId == actor, ct)) return NotRegistered();
        try
        {
            if (!await IsEligibleAsync(session, actor, http, roster, issuing: true, ct)) return Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
        if (session.Mode == "ONSITE" && !AttendanceChallenge.InsideGeofence(session, request.Location, configuration))
            return ApiOperations.Error(403, "LOCATION_OUTSIDE_POLICY", "Provide an accurate location inside the geofence or request manual confirmation.");
        if (await db.ActivityAttendances.AnyAsync(x => x.SessionId == sessionId && x.UserId == actor
                && (x.VerificationStatus == "VERIFIED" || x.VerificationStatus == "REVOKED"), ct)) return UsedCode();

        var now = ActivitySessionEndpoints.Now(http);
        if (!IsOpen(session, now)) return Closed();
        var (code, record) = await AttendanceChallenge.IssueAsync(session, actor, now, configuration, db, ct);
        if (record.RedeemedAt.HasValue) return UsedCode();
        return Results.Ok(new { challenge = code, sessionId, expiresAt = record.ExpiresAt, serverTime = now });
    }

    /// <summary>
    /// Ban tổ chức lấy mã QR dùng chung cho phiên đang mở. Không ghi mã xuống DB:
    /// mã là HMAC của activity/session/version/slot 5 phút, do đó vô hiệu ngay khi
    /// phiên thay đổi hoặc khi sang slot mới.
    /// </summary>
    internal static async Task<IResult> IssueSharedCodeAsync(int activityId, int sessionId, ActivityDbContext db,
        HttpContext http, ClubAccessClient access, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var session = await db.Sessions.AsNoTracking().Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == sessionId && x.ActivityId == activityId, ct);
        if (session is null) return Results.NotFound();
        try
        {
            if (!await CanRedeemAsync(session.Activity, http, access, ct)) return Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
        var now = ActivitySessionEndpoints.Now(http);
        if (!IsOpen(session, now)) return Closed();
        if (!AttendanceChallenge.Configured(configuration)) return Unconfigured();
        if (!IsConfigured(session)) return ApiOperations.Error(409, "QR_NOT_CONFIGURED", "This session is configured for manual attendance.");
        return Results.Ok(new
        {
            code = AttendanceChallenge.IssueShared(session, now, configuration),
            activityId,
            sessionId,
            expiresAt = AttendanceChallenge.SharedExpiry(session, now),
            serverTime = now
        });
    }

    internal static async Task<IResult> IssueSelfCodeAsync(int activityId, int sessionId, ActivityDbContext db,
        HttpContext http, [FromServices] ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var session = await db.Sessions.Include(x => x.Activity).SingleOrDefaultAsync(x => x.Id == sessionId && x.ActivityId == activityId, ct);
        if (session is null) return Results.NotFound();
        if (!AttendanceChallenge.Configured(configuration)) return Unconfigured();
        var actor = http.User.GetUserId();
        var error = await ParticipantErrorAsync(session, actor, db, http, roster, ct);
        if (error is not null) return error;
        if (await db.ActivityAttendances.AnyAsync(x => x.SessionId == sessionId && x.UserId == actor &&
            (x.VerificationStatus == "VERIFIED" || x.VerificationStatus == "REVOKED"), ct)) return UsedCode();
        var now = ActivitySessionEndpoints.Now(http);
        if (!IsOpen(session, now) || !IsConfigured(session)) return Closed();
        return Results.Ok(new { challenge = AttendanceChallenge.IssueSelf(session, actor, now, configuration), sessionId,
            expiresAt = AttendanceChallenge.SharedExpiry(session, now), serverTime = now });
    }

    internal static async Task<IResult> SelfCheckInAsync(int activityId, int sessionId, PersonalAttendanceCodeRequest request,
        ActivityDbContext db, HttpContext http, [FromServices] ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        var session = await db.Sessions.Include(x => x.Activity).SingleOrDefaultAsync(x => x.Id == sessionId && x.ActivityId == activityId, ct);
        if (session is null) return Results.NotFound();
        var error = await ParticipantErrorAsync(session, http.User.GetUserId(), db, http, roster, ct);
        if (error is not null) return error;
        return await RecordSelfAsync(session, request, request.Location, null, db, http, configuration, ct);
    }

    internal static async Task<IResult> PreviewSharedCodeAsync(int activityId, SharedAttendanceCodeRequest request,
        ActivityDbContext db, HttpContext http, [FromServices] ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var outcome = await ValidateSharedCodeAsync(activityId, request, db, http, roster, configuration, ct);
        if (outcome.Error is not null) return outcome.Error;
        var session = outcome.Session!;
        var now = ActivitySessionEndpoints.Now(http);
        return Results.Ok(new
        {
            activityId,
            title = session.Activity.Title,
            clubName = session.Activity.ClubName,
            sessionId = session.Id,
            startTime = session.StartTimeUtc,
            endTime = session.EndTimeUtc,
            location = string.IsNullOrWhiteSpace(session.Location) ? session.Activity.Location : session.Location,
            mode = session.Mode,
            requiresLocation = session.Mode == "ONSITE",
            expiresAt = AttendanceChallenge.SharedExpiry(session, now),
            serverTime = now
        });
    }

    internal static async Task<IResult> RedeemSharedCodeAsync(int activityId, SharedAttendanceCodeRequest request,
        ActivityDbContext db, HttpContext http, [FromServices] ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        var outcome = await ValidateSharedCodeAsync(activityId, request, db, http, roster, configuration, ct);
        if (outcome.Error is not null) return outcome.Error;
        return await RecordSelfAsync(outcome.Session!, request, request.Location, request.Code, db, http, configuration, ct);
    }

    private static async Task<IResult> RecordSelfAsync<T>(ActivitySession session, T request, AttendanceLocation? location, string? code,
        ActivityDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct) where T : class
    {
        var activityId = session.ActivityId;
        var actor = http.User.GetUserId();
        return await ApiOperations.ExecuteAsync(http, db, request, async () =>
        {
            await db.Entry(session).ReloadAsync(ct);
            await db.Entry(session.Activity).ReloadAsync(ct);
            var now = ActivitySessionEndpoints.Now(http);
            if (!IsOpen(session, now) || !IsConfigured(session)) return Closed();
            var method = "SELF_CHECK_IN";
            if (code is not null)
            {
                if (AttendanceChallenge.IsCurrentSelf(code, session, actor, now, configuration)) method = "SELF_QR";
                else if (AttendanceChallenge.IsCurrentShared(code, session, now, configuration)) method = "SHARED_QR";
                else return InvalidCode();
            }
            if (session.Mode == "ONSITE" && !AttendanceChallenge.InsideGeofence(session, location, configuration))
                return ApiOperations.Error(403, "LOCATION_OUTSIDE_POLICY", "Provide an accurate location inside the geofence or request manual confirmation.");
            var participant = await db.ActivityParticipants.SingleOrDefaultAsync(x => x.ActivityId == activityId && x.UserId == actor, ct);
            if (participant is null) return NotRegistered();
            var existing = await db.ActivityAttendances.SingleOrDefaultAsync(x => x.SessionId == session.Id && x.UserId == actor, ct);
            if (existing?.VerificationStatus is "VERIFIED" or "REVOKED") return UsedCode();
            var row = existing ?? new ActivityAttendance
            {
                ActivityId = activityId,
                SessionId = session.Id,
                UserId = actor,
                FullName = participant.FullName,
                AttendanceDate = WeeklyAttendanceRules.GetVietnamDate(session.StartTimeUtc),
                CreatedAtUtc = now
            };
            row.Status = AttendanceStatuses.Present;
            row.VerificationStatus = "VERIFIED";
            row.VerificationMethod = method;
            row.RecognitionStatus = "PENDING";
            row.CheckedInAtUtc = now;
            row.CheckedInByUserId = actor;
            row.Version = Guid.NewGuid();
            row.Note = null;
            if (existing is null) db.ActivityAttendances.Add(row);
            await db.SaveChangesAsync(ct);
            db.AddOutboxMessage(new AttendanceVerifiedEvent(Guid.NewGuid(), now, actor, row.Id,
                row.VerificationMethod, null, ActivitySessionEndpoints.Source(session)), ExperienceRoutingKeys.AttendanceVerified);
            await db.SaveChangesAsync(ct);
            return Results.Ok(Response(row));
        }, ct);
    }

    private static async Task<(ActivitySession? Session, IResult? Error)> ValidateSharedCodeAsync(int activityId,
        SharedAttendanceCodeRequest request, ActivityDbContext db, HttpContext http, ClubMemberRosterClient roster,
        IConfiguration configuration, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Code)) return (null, InvalidCode());
        var now = ActivitySessionEndpoints.Now(http);
        if (!AttendanceChallenge.Configured(configuration)) return (null, Unconfigured());
        var sessions = await db.Sessions.Include(x => x.Activity).Where(x => x.ActivityId == activityId
            && x.Status == "SCHEDULED" && x.Activity.Status == ActivityStatuses.Scheduled).ToListAsync(ct);
        if (sessions.Count == 0) return (null, Results.NotFound());
        var actor = http.User.GetUserId();
        var session = sessions.SingleOrDefault(x => IsOpen(x, now) && IsConfigured(x)
            && (AttendanceChallenge.IsCurrentShared(request.Code, x, now, configuration)
                || AttendanceChallenge.IsCurrentSelf(request.Code, x, actor, now, configuration)));
        if (session is null)
        {
            if (!sessions.Any(x => IsOpen(x, now))) return (null, Closed());
            return (null, InvalidCode());
        }
        return (session, await ParticipantErrorAsync(session, actor, db, http, roster, ct));
    }

    private static async Task<IResult?> ParticipantErrorAsync(ActivitySession session, int actor, ActivityDbContext db,
        HttpContext http, ClubMemberRosterClient roster, CancellationToken ct)
    {
        if (!await db.ActivityParticipants.AnyAsync(x => x.ActivityId == session.ActivityId && x.UserId == actor, ct)) return NotRegistered();
        try
        {
            return await IsEligibleAsync(session, actor, http, roster, issuing: true, ct) ? null : Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
    }

    internal static async Task<IResult> ResolveCodeAsync(int activityId, ResolveAttendanceCodeRequest request,
        ActivityDbContext db, HttpContext http, ClubAccessClient access, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var activity = await db.Activities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == activityId, ct);
        if (activity is null) return Results.NotFound();
        try
        {
            if (!await CanRedeemAsync(activity, http, access, ct)) return Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
        if (!AttendanceChallenge.Configured(configuration)) return Unconfigured();
        var code = await AttendanceChallenge.FindAsync(request.Code, activityId, db, ct);
        if (code?.ParticipantUserId is not int participantId || participantId == http.User.GetUserId()) return InvalidCode();
        var session = await db.Sessions.AsNoTracking().Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == code.SessionId && x.ActivityId == activityId, ct);
        var now = ActivitySessionEndpoints.Now(http);
        if (session is null || !IsOpen(session, now) || !AttendanceChallenge.IsCurrent(code, session, now, configuration)) return InvalidCode();
        if (code.RedeemedAt.HasValue) return UsedCode();
        var participant = await db.ActivityParticipants.AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId && x.UserId == participantId, ct);
        if (participant is null) return NotRegistered();
        return Results.Ok(new { activityId, sessionId = session.Id, participantName = participant.FullName,
            expiresAt = code.ExpiresAt, serverTime = now });
    }

    internal static object Response(ActivityAttendance row) => new
    {
        attendanceId = row.Id, activityId = row.ActivityId, sessionId = row.SessionId, status = row.VerificationStatus,
        attendanceStatus = row.Status, verificationMethod = row.VerificationMethod, verifiedAt = row.CheckedInAtUtc,
        contributionId = row.ContributionId, recognitionStatus = row.RecognitionStatus, version = row.Version
    };

    internal static async Task<IResult> CheckInAsync(int activityId, SessionCheckInRequest request, ActivityDbContext db,
        HttpContext http, ClubMemberRosterClient roster, IConfiguration configuration, CancellationToken ct)
    {
        if (request.SessionId <= 0 || string.IsNullOrWhiteSpace(request.Challenge)) return InvalidCode();
        var session = await db.Sessions.Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == request.SessionId && x.ActivityId == activityId, ct);
        if (session is null) return Results.NotFound();
        var actor = http.User.GetUserId();
        try
        {
            if (!await CanRedeemAsync(session.Activity, http, http.RequestServices.GetRequiredService<ClubAccessClient>(), ct))
                return Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
        if (!IsOpen(session, ActivitySessionEndpoints.Now(http))) return Closed();
        if (!AttendanceChallenge.Configured(configuration)) return Unconfigured();
        var code = await AttendanceChallenge.FindAsync(request.Challenge, activityId, db, ct);
        if (code?.ParticipantUserId is not int participantId || participantId == actor ||
            !AttendanceChallenge.IsCurrent(code, session, ActivitySessionEndpoints.Now(http), configuration)) return InvalidCode();
        try
        {
            if (!await IsEligibleAsync(session, participantId, http, roster, issuing: false, ct)) return Results.Forbid();
        }
        catch (HttpRequestException) { return ApiOperations.Error(503, "ATTENDANCE_AUTHORITY_UNAVAILABLE", "Attendance authority is unavailable."); }
        if (!await db.ActivityParticipants.AnyAsync(x => x.ActivityId == activityId && x.UserId == participantId, ct)) return NotRegistered();

        return await ApiOperations.ExecuteAsync(http, db, request, async () =>
        {
            await db.Entry(session).ReloadAsync(ct);
            await db.Entry(session.Activity).ReloadAsync(ct);
            var now = ActivitySessionEndpoints.Now(http);
            if (!IsOpen(session, now)) return Closed();
            var currentCode = await db.AttendanceQrCodes.SingleOrDefaultAsync(x => x.CodeHash == code.CodeHash, ct);
            if (!AttendanceChallenge.IsCurrent(currentCode, session, now, configuration)) return InvalidCode();
            if (currentCode!.RedeemedAt.HasValue) return UsedCode();
            var participant = await db.ActivityParticipants.SingleOrDefaultAsync(x => x.ActivityId == activityId && x.UserId == participantId, ct);
            if (participant is null) return NotRegistered();
            var existing = await db.ActivityAttendances.SingleOrDefaultAsync(x => x.SessionId == session.Id && x.UserId == participantId, ct);
            if (existing?.VerificationStatus is "VERIFIED" or "REVOKED") return UsedCode();
            var row = existing ?? new ActivityAttendance
            {
                ActivityId = activityId, SessionId = session.Id, UserId = participantId, FullName = participant.FullName,
                AttendanceDate = WeeklyAttendanceRules.GetVietnamDate(session.StartTimeUtc), CreatedAtUtc = now
            };
            currentCode.RedeemedAt = now;
            currentCode.RedeemedByUserId = actor;
            row.Status = AttendanceStatuses.Present; row.VerificationStatus = "VERIFIED"; row.VerificationMethod = "ROTATING_QR";
            row.RecognitionStatus = "PENDING"; row.CheckedInAtUtc = now; row.CheckedInByUserId = actor; row.Version = Guid.NewGuid();
            row.Note = null;
            if (existing is null) db.ActivityAttendances.Add(row);
            await db.SaveChangesAsync(ct);
            db.AddOutboxMessage(new AttendanceVerifiedEvent(Guid.NewGuid(), now, participantId, row.Id,
                row.VerificationMethod, null, ActivitySessionEndpoints.Source(session)), ExperienceRoutingKeys.AttendanceVerified);
            return Results.Ok(Response(row));
        }, ct);
    }

    private static async Task<bool> IsEligibleAsync(ActivitySession session, int participantId, HttpContext http,
        ClubMemberRosterClient roster, bool issuing, CancellationToken ct)
    {
        var profiles = http.RequestServices.GetRequiredService<CurrentUserProfileClient>();
        if (!session.Activity.IsInternal)
            return await ActivityEligibility.ResolveAsync(session.Activity, participantId, session.StartTimeUtc, profiles,
                http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>(), ct) is not null;
        var profile = (await profiles.GetAsync([participantId], ct)).GetValueOrDefault(participantId);
        if (profile is not { IsActive: true, IsLocked: false }) return false;
        if (issuing)
        {
            var member = await roster.GetMyApprovedMembershipAsync(session.Activity.ClubId, participantId, http.GetBearerToken(), ct);
            return member is not null && (member.ReviewedAtUtc ?? member.RequestedAtUtc) <= session.StartTimeUtc;
        }
        var members = await roster.ResolveByUserIdsAsync(session.Activity.ClubId, [participantId], http.GetBearerToken(), ct);
        return members.Any(x => x.UserId == participantId && x.Status == "Approved" && x.JoinedAtUtc <= session.StartTimeUtc);
    }
}
