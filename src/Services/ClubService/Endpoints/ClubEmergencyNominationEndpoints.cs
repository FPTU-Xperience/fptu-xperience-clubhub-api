using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Messaging;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using ClubService.Data;
using ClubService.Models;
using ClubService.Services;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;
using static ClubService.Services.ClubRolloverWorkflow;

namespace ClubService.Endpoints;

public static partial class ClubRolloverEndpoints
{
    private sealed record NominationInput(int UserId, string SemesterId, Guid ExpectedClubVersion, Guid ExpectedRosterVersion, string Reason);
    private sealed record NominationDecision(Guid ExpectedVersion, Guid ExpectedClubVersion, string Decision, bool AcceptClubRules = false, bool CommittedToParticipate = false, string? Reason = null);
    private sealed record CancelInput(Guid ExpectedVersion, string Reason);

    private static void Paused(Club club) => Check(!club.IsActive && club.PausedAtUtc.HasValue && club.DeletedAtUtc is null,
        409, "CLUB_NOT_PAUSED", "Emergency nomination is available only for a paused club.");
    private static async Task<RosterLookupResult> CandidateRoster(Club club, string semester, int userId, HttpContext http, CancellationToken ct)
    {
        var result = await http.RequestServices.GetRequiredService<SemesterRosterClient>().LookupAsync(new(semester, club.CampusCode, UserId: userId), ct);
        Check(result.Availability == "AVAILABLE" && result.Items.SingleOrDefault(x => x.UserId == userId) is { Eligible: true },
            422, "NOMINEE_NOT_ELIGIBLE", "The nominee must be an eligible active student in the current campus roster.");
        return result;
    }
    private static async Task CandidateDuties(int clubId, int userId, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        Check(!await db.ClubManagerAssignments.AnyAsync(x => x.IsActive && x.ManagerUserId == userId, ct),
            409, "OWNER_ALREADY_ASSIGNED", "The nominee already holds active club ownership.");
        Check(!await db.ClubMemberships.AnyAsync(x => x.ClubId == clubId && x.UserId == userId && x.Status == ClubMembershipStatuses.Approved && x.Role == ClubMemberRoles.Treasurer, ct)
            && !(await ClubGovernancePolicy.GroupTreasurers(db, clubId, http, ct)).Contains(userId),
            409, "OWNER_TREASURER_CONFLICT", "Resolve the nominee's financial duty before offering ownership.");
    }
    private static async Task<IResult> Candidates(int clubId, string semesterId, string search, int? page,
        ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var club = await Reviewer(clubId, db, http, ct); Paused(club);
        Check(search?.Trim().Length is >= 2 and <= 100 && (page ?? 1) is >= 1 and <= 100000, 400, "INVALID_CANDIDATE_SEARCH", "Search by 2–100 characters with a positive page.");
        var owners = await db.ClubManagerAssignments.AsNoTracking().Where(x => x.IsActive).Select(x => x.ManagerUserId).ToArrayAsync(ct);
        var result = await http.RequestServices.GetRequiredService<SemesterRosterClient>().LookupAsync(new(semesterId, club.CampusCode, search!.Trim(), page ?? 1, 20, owners), ct);
        Check(result.Availability == "AVAILABLE", 409, "ROSTER_UNAVAILABLE", "Choose a committed active-semester roster.");
        return Results.Ok(result);
    }
    private static async Task<IResult> Nominations(int clubId, int? page, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        await Reviewer(clubId, db, http, ct);
        var current = page ?? 1; Check(current is >= 1 and <= 100000, 400, "INVALID_PAGE", "Use a positive nomination page.");
        var query = db.Set<ClubEmergencyNomination>().AsNoTracking().Where(x => x.ClubId == clubId);
        return Results.Ok(new { page = current, pageSize = 20, total = await query.CountAsync(ct),
            items = await query.OrderByDescending(x => x.ProposedAtUtc).ThenBy(x => x.Id).Skip((current - 1) * 20).Take(20).ToArrayAsync(ct) });
    }
    private static async Task<IResult> Nominate(int clubId, NominationInput input, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var club = await Reviewer(clubId, db, http, ct);
        Check(input.Reason?.Trim().Length is >= 5 and <= 1000 && input.UserId > 0, 400, "NOMINATION_REASON_REQUIRED", "Choose a student and provide a reason of 5–1000 characters.");
        Check(input.UserId != http.User.GetUserId(), 403, "SELF_NOMINATION_FORBIDDEN", "A different campus reviewer must nominate this student.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await Reviewer(clubId, db, http, ct); await db.Entry(club).ReloadAsync(ct); Paused(club);
            Check(club.ConcurrencyToken == input.ExpectedClubVersion, 409, "STALE_CLUB", "Reload the paused club before nomination.");
            Check(!await db.ClubManagerAssignments.AnyAsync(x => x.ClubId == clubId && x.IsActive, ct)
                && !await db.Set<ClubEmergencyNomination>().AnyAsync(x => x.ClubId == clubId && x.Status == "PENDING", ct),
                409, "NOMINATION_ALREADY_PENDING", "Resolve the current owner or pending nomination first.");
            var roster = await CandidateRoster(club, input.SemesterId, input.UserId, http, ct);
            Check(roster.Version == input.ExpectedRosterVersion, 409, "ROSTER_CHANGED", "Reload the candidate from the current roster.");
            await CandidateDuties(clubId, input.UserId, db, http, ct);
            var pauseId = await db.Set<ClubSemesterTransition>().Where(x => x.ClubId == clubId && x.CommittedAtUtc == club.PausedAtUtc).Select(x => x.Id).SingleOrDefaultAsync(ct);
            Check(pauseId != Guid.Empty, 409, "PAUSE_HISTORY_REQUIRED", "The paused club needs its authoritative semester transition.");
            var row = new ClubEmergencyNomination { ClubId = clubId, UserId = input.UserId, StudentName = roster.Items.Single(x => x.UserId == input.UserId).FullName,
                PauseTransitionId = pauseId, SemesterId = roster.SemesterId, RosterVersion = roster.Version, ProposedBy = http.User.GetUserId(), ProposedAtUtc = Now(http), Reason = input.Reason!.Trim() };
            db.Add(row); club.ConcurrencyToken = Guid.NewGuid();
            ClubGovernanceAudit.Record(db, clubId, "LEADERSHIP", "EMERGENCY_OWNER_NOMINATED", row.Reason, row, http, userId: row.UserId);
            db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), Now(http), clubId, [row.UserId], "EMERGENCY_OWNER_NOMINATION",
                "Bạn được đề cử làm Chủ nhiệm CLB đang tạm dừng", "/my-clubs"), ExperienceRoutingKeys.Notification);
            return Results.Created($"/api/clubs/{clubId}/emergency-nominations/{row.Id}", new { nomination = row, clubVersion = club.ConcurrencyToken });
        }, ct);
    }
    private static async Task<IResult> OwnNominations(int? page, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var current = page ?? 1; Check(current is >= 1 and <= 100000, 400, "INVALID_PAGE", "Use a positive nomination page.");
        var actor = http.User.GetUserId();
        var query = from nomination in db.Set<ClubEmergencyNomination>().AsNoTracking()
            join club in db.Clubs.AsNoTracking() on nomination.ClubId equals club.Id
            where nomination.UserId == actor
            select new { nomination.Id, nomination.ClubId, clubName = club.Name, nomination.Version, clubVersion = club.ConcurrencyToken,
                nomination.Status, nomination.SemesterId, nomination.ProposedAtUtc, nomination.DecidedAtUtc, nomination.Reason,
                canRespond = nomination.Status == "PENDING", canAccept = nomination.Status == "PENDING" && !club.IsActive && club.PausedAtUtc != null && club.DeletedAtUtc == null };
        return Results.Ok(new { page = current, pageSize = 20, total = await query.CountAsync(ct),
            items = await query.OrderByDescending(x => x.ProposedAtUtc).ThenBy(x => x.Id).Skip((current - 1) * 20).Take(20).ToArrayAsync(ct) });
    }
    private static async Task<IResult> CancelNomination(int clubId, Guid id, CancelInput input, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        await Reviewer(clubId, db, http, ct);
        Check(input.Reason?.Trim().Length is >= 5 and <= 1000, 400, "REASON_REQUIRED", "Provide a cancellation reason of 5–1000 characters.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var club = await Reviewer(clubId, db, http, ct); Paused(club);
            var row = await db.Set<ClubEmergencyNomination>().SingleOrDefaultAsync(x => x.Id == id && x.ClubId == clubId, ct);
            Check(row is not null && row.Status == "PENDING" && row.Version == input.ExpectedVersion, 409, "STALE_NOMINATION", "Reload the pending nomination.");
            row!.Status = "CANCELLED"; row.DecidedAtUtc = Now(http); row.Version = Guid.NewGuid(); club.ConcurrencyToken = Guid.NewGuid();
            ClubGovernanceAudit.Record(db, clubId, "LEADERSHIP", "EMERGENCY_NOMINATION_CANCELLED", input.Reason!.Trim(), row, http, userId: row.UserId);
            db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), Now(http), clubId, [row.UserId], "EMERGENCY_NOMINATION_CANCELLED", "Đề cử Chủ nhiệm đã được thu hồi", "/my-clubs"), ExperienceRoutingKeys.Notification);
            return Results.Ok(new { row.Id, row.Version, row.Status, clubVersion = club.ConcurrencyToken });
        }, ct);
    }
    private static async Task<IResult> DecideNomination(int clubId, Guid id, NominationDecision input, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var actor = http.User.GetUserId();
        var initial = await db.Set<ClubEmergencyNomination>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.ClubId == clubId && x.UserId == actor, ct);
        if (initial is null) return Results.NotFound();
        Check(input.Decision is "ACCEPT" or "DECLINE" && (input.Reason?.Length ?? 0) <= 1000, 400, "INVALID_NOMINATION_DECISION", "Choose acceptance or decline.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var row = await db.Set<ClubEmergencyNomination>().SingleAsync(x => x.Id == id, ct);
            var club = await db.Clubs.SingleAsync(x => x.Id == clubId, ct);
            var profile = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actor], ct)).GetValueOrDefault(actor);
            Check(profile is { IsActive: true, IsLocked: false }, 403, "ACCOUNT_UNAVAILABLE", "An active account is required.");
            Check(row.UserId == actor && row.Status == "PENDING" && row.Version == input.ExpectedVersion && club.ConcurrencyToken == input.ExpectedClubVersion,
                409, "STALE_NOMINATION", "Reload the current nomination before responding.");
            if (input.Decision == "ACCEPT")
            {
                Paused(club);
                Check(input.AcceptClubRules && input.CommittedToParticipate && profile!.CampusCode == club.CampusCode,
                    400, "NOMINEE_CONSENT_REQUIRED", "Accept club rules and commit to participation in the club's campus.");
                Check(!await db.ClubManagerAssignments.AnyAsync(x => x.ClubId == clubId && x.IsActive, ct), 409, "OWNER_ALREADY_ASSIGNED", "The club already has a current owner.");
                var roster = await CandidateRoster(club, row.SemesterId, actor, http, ct);
                await CandidateDuties(clubId, actor, db, http, ct);
                var member = await db.ClubMemberships.SingleOrDefaultAsync(x => x.ClubId == clubId && x.UserId == actor, ct);
                Check(member is null || member.Status == ClubMembershipStatuses.Approved, 409, "MEMBERSHIP_RECONCILIATION_REQUIRED", "Resolve the existing application before accepting ownership.");
                var previousVersion = member?.ConcurrencyToken ?? Guid.Empty; var previousStatus = member?.Status ?? "NONE";
                if (member is null)
                {
                    member = new ClubMembership { ClubId = clubId, UserId = actor, Source = "EMERGENCY", FullName = profile!.DisplayName, Email = profile.Email,
                        Status = ClubMembershipStatuses.Approved, Role = ClubMemberRoles.Member, AcceptedClubRules = true, CommittedToParticipate = true,
                        ConsentedAtUtc = Now(http), ReviewedAtUtc = Now(http), ReviewedByUserId = row.ProposedBy, RequestedAtUtc = Now(http),
                        SemesterId = roster.SemesterId, RosterCampusCode = roster.CampusCode, RosterRevisionId = roster.RevisionId, RosterVersion = roster.Version };
                    db.ClubMemberships.Add(member);
                }
                member.AcceptedClubRules = true; member.CommittedToParticipate = true; member.ConsentedAtUtc = Now(http);
                member.SemesterId = roster.SemesterId; member.RosterCampusCode = roster.CampusCode; member.RosterRevisionId = roster.RevisionId; member.RosterVersion = roster.Version;
                await db.SaveChangesAsync(ct);
                db.MembershipActions.Add(new ClubMembershipAction { MembershipId = member.Id, ActorUserId = actor, Action = "EMERGENCY_OWNER_CONSENT",
                    PreviousStatus = previousStatus, Status = member.Status, PreviousVersion = previousVersion, Version = member.ConcurrencyToken, OccurredAtUtc = Now(http) });
                db.ClubManagerAssignments.Add(new ClubManagerAssignment { ClubId = clubId, ManagerUserId = actor, ManagerName = profile!.DisplayName, AssignedAtUtc = Now(http) });
                club.IsActive = true; club.PausedAtUtc = null; club.PausedReason = null;
                row.Status = "ACCEPTED"; row.RosterVersion = roster.Version;
            }
            else row.Status = "DECLINED";
            row.Version = Guid.NewGuid(); row.DecidedAtUtc = Now(http); club.ConcurrencyToken = Guid.NewGuid();
            ClubGovernanceAudit.Record(db, clubId, "LEADERSHIP", "EMERGENCY_NOMINATION_" + row.Status, input.Reason?.Trim() ?? "", row, http, userId: actor);
            db.AddOutboxMessage(new ClubAccessInvalidatedEvent(Guid.NewGuid(), Now(http), clubId, [actor]), EventRoutingKeys.ClubAccessInvalidated);
            db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), Now(http), clubId, [actor, row.ProposedBy], "EMERGENCY_NOMINATION_" + row.Status,
                row.Status == "ACCEPTED" ? "Chủ nhiệm đã chấp nhận; CLB hoạt động trở lại" : "Đề cử bị từ chối; CLB tiếp tục tạm dừng", "/my-clubs"), ExperienceRoutingKeys.Notification);
            return Results.Ok(new { row.Id, row.Version, row.Status, clubVersion = club.ConcurrencyToken, lifecycleStatus = club.IsActive ? "ACTIVE" : "PAUSED" });
        }, ct);
    }
}
