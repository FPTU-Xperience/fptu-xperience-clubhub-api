using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Services;

internal static class ActivityClubPause
{
    internal static async Task ApplyAsync(ClubPausedEvent message, ActivityDbContext db, ClubExperienceAuthorityClient clubs, CancellationToken ct)
    {
        var proof = await clubs.PauseAsync(message.ClubId, message.EventId, ct);
        if (proof.TransitionId != message.EventId || proof.ClubId != message.ClubId || proof.CampusCode != message.CampusCode || proof.PausedAtUtc != message.OccurredAtUtc)
            throw new HttpRequestException("The club pause event does not match its committed source.");
        var scheduled = await db.Activities.Where(x => x.ClubId == message.ClubId && x.OrganizerCampusCode == null
            && (x.Status == ActivityStatuses.Scheduled || x.Status == ActivityStatuses.Postponed)).ToArrayAsync(ct);
        foreach (var activity in scheduled.Where(x => (x.Status == ActivityStatuses.Postponed || x.StartTimeUtc >= proof.PausedAtUtc)
            && (x.CreatedAtUtc <= proof.PausedAtUtc || !proof.ReactivatedAtUtc.HasValue || x.CreatedAtUtc < proof.ReactivatedAtUtc)))
        {
            if (await db.Set<ActivityClosingReport>().AnyAsync(x => x.ActivityId == activity.Id && (x.Status == "APPROVED" || x.Status == "FINALIZED"), ct)) continue;
            var before = new { activity.Status, activity.PublicationStatus, activity.Version };
            activity.Status = ActivityStatuses.Cancelled; activity.PublicationStatus = "CANCELLED";
            activity.Version = Guid.NewGuid(); activity.CampusPublishAtUtc = null; activity.UpdatedAtUtc = message.OccurredAtUtc;
            var execution = await db.Set<ActivityExecution>().SingleOrDefaultAsync(x => x.ActivityId == activity.Id, ct);
            if (execution is not null) { execution.IsPublished = false; execution.PublishAtUtc = null; execution.Version++; execution.PublicationVersion++; }
            foreach (var session in await db.Sessions.Where(x => x.ActivityId == activity.Id && x.Status != "CANCELLED").ToArrayAsync(ct))
            { session.Status = "CANCELLED"; session.Version = Guid.NewGuid(); }
            foreach (var booking in await db.Set<ActivityBooking>().Where(x => x.Session.ActivityId == activity.Id && (x.Status == "PENDING" || x.Status == "CONFIRMED")).ToArrayAsync(ct))
            { booking.Status = "CANCELLED"; booking.Version = Guid.NewGuid(); booking.ProcessedAtUtc = message.OccurredAtUtc; booking.ProcessedByUserId = message.ActorId; }
            foreach (var attendance in await db.ActivityAttendances.Where(x => x.ActivityId == activity.Id && x.VerificationStatus == "VERIFIED").ToArrayAsync(ct))
            { attendance.VerificationStatus = "REVOKED"; attendance.RecognitionStatus = "REVOCATION_PENDING"; attendance.Version = Guid.NewGuid(); }
            db.SessionAudits.Add(new ActivitySessionAudit { ActivityId = activity.Id, Action = "CLUB_PAUSED_NOT_HELD", ActorId = message.ActorId,
                Reason = message.Reason, Version = activity.Version, CreatedAtUtc = message.OccurredAtUtc,
                SnapshotJson = JsonSerializer.Serialize(new { pauseId = message.EventId, before, after = new { activity.Status, activity.PublicationStatus, activity.Version } }) });
            db.AddOutboxMessage(new ExperienceSourceCancelledEvent(Guid.NewGuid(), message.OccurredAtUtc, activity.Id, null, activity.ClubId, message.ActorId,
                "Club paused: " + message.Reason) { FundingReservationId = activity.FundingReservationId }, ExperienceRoutingKeys.SourceCancelled);
            var recipients = await db.ActivityParticipants.Where(x => x.ActivityId == activity.Id).Select(x => x.UserId)
                .Union(db.Set<ActivityStaffAssignment>().Where(x => x.ActivityId == activity.Id).Select(x => x.UserId)).Distinct().ToArrayAsync(ct);
            if (recipients.Length > 0) db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), message.OccurredAtUtc, activity.ClubId, recipients,
                "CLUB_PAUSED_ACTIVITY_NOT_HELD", "Hoạt động không tổ chức do CLB tạm dừng", $"/activities/{activity.Id}"), ExperienceRoutingKeys.Notification);
        }
    }
}
