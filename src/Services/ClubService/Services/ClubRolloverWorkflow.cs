using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Messaging;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using ClubService.Data;
using ClubService.Endpoints;
using ClubService.Models;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;

namespace ClubService.Services;

internal sealed record RolloverMember(int Id, int UserId, string DisplayName, Guid Version, bool PreviouslyActive, bool CurrentlyActive, bool WillEnd);
internal sealed record RolloverPlan(int ClubId, string ClubName, string CampusCode, Guid ClubVersion,
    RolloverRosterPair Rosters, RolloverMember[] Members, int? PreviousOwnerId, int? SuccessorId,
    string? SuccessorName, string LeadershipAction, string Fingerprint);

internal static class ClubRolloverWorkflow
{
    internal static DateTimeOffset Now(HttpContext http) => http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
    internal static string Json(object value) => JsonSerializer.Serialize(value, ClubGovernancePolicy.Json);
    internal static string Digest(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json(value))));
    internal static async Task<Club> Reviewer(int clubId, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        Check(http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin), 403, "CAMPUS_REVIEW_REQUIRED", "Current campus staff authority is required.");
        var club = await db.Clubs.SingleOrDefaultAsync(x => x.Id == clubId && x.DeletedAtUtc == null, ct);
        Check(club is not null, 404, "CLUB_NOT_FOUND", "The current club does not exist.");
        var actor = http.User.GetUserId();
        var profile = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actor], ct)).GetValueOrDefault(actor);
        Check(profile is { IsActive: true, IsLocked: false } && (http.User.IsInRole(AuthRoles.Admin) || profile.CampusCode == club!.CampusCode),
            403, "CAMPUS_SCOPE_DENIED", "Current staff account and club campus must agree.");
        return club!;
    }

    internal static async Task<RolloverPlan> Plan(Club club, string from, string to, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        Check(club.IsActive && club.PausedAtUtc is null && club.DeletedAtUtc is null, 409, "CLUB_NOT_ACTIVE", "Only an active club can enter a semester transition.");
        var roster = http.RequestServices.GetRequiredService<SemesterRosterClient>();
        var proof = await roster.RolloverAsync(from, to, club.CampusCode, ct);
        Check(proof.Previous.CampusCode == club.CampusCode && proof.Current.CampusCode == club.CampusCode
            && proof.Current.IsActive && proof.Previous.SemesterKey != proof.Current.SemesterKey && proof.Previous.StartsAt < proof.Current.StartsAt,
            503, "INVALID_ROLLOVER_PROOF", "The authoritative rollover roster pair is invalid.");
        Check(!await db.Set<ClubSemesterTransition>().AnyAsync(x => x.ClubId == club.Id && x.TargetSemesterKey == proof.Current.SemesterKey, ct),
            409, "ROLLOVER_ALREADY_APPLIED", "This club already completed the target semester transition.");
        var earlier = await db.Set<ClubSemesterTransition>().AsNoTracking().Where(x => x.ClubId == club.Id).Select(x => x.SnapshotJson).ToArrayAsync(ct);
        Check(earlier.All(x => JsonSerializer.Deserialize<RolloverPlan>(x, ClubGovernancePolicy.Json)!.Rosters.Current.StartsAt < proof.Current.StartsAt),
            409, "ROLLOVER_OUT_OF_ORDER", "A semester transition cannot move this club backward.");
        var members = await db.ClubMemberships.AsNoTracking().Where(x => x.ClubId == club.Id && x.Status == ClubMembershipStatuses.Approved).OrderBy(x => x.Id).ToArrayAsync(ct);
        Check(members.Length <= 10000, 422, "ROLLOVER_SIZE_EXCEEDED", "This club requires a bounded bulk membership transition.");
        var oldActive = proof.Previous.ActiveUserIds.ToHashSet(); var active = proof.Current.ActiveUserIds.ToHashSet();
        var owner = await db.ClubManagerAssignments.AsNoTracking().SingleOrDefaultAsync(x => x.ClubId == club.Id && x.IsActive, ct);
        var appointments = await db.Set<ClubViceAppointment>().AsNoTracking().Where(x => x.ClubId == club.Id && x.Status == "APPROVED").OrderBy(x => x.Id).ToArrayAsync(ct);
        var terms = await db.Set<ClubGovernanceTerm>().AsNoTracking().Where(x => x.ClubId == club.Id
            && (x.SemesterId == proof.Previous.SemesterKey || x.SemesterId == proof.Current.SemesterKey)).OrderBy(x => x.SemesterId).ToArrayAsync(ct);
        var revisions = terms.Select(x => x.RevisionId).ToArray();
        var configurations = await db.Set<ClubGovernanceRevision>().AsNoTracking().Where(x => revisions.Contains(x.Id)).OrderBy(x => x.Id).ToArrayAsync(ct);
        var treasury = configurations.SelectMany(x => ClubGovernancePolicy.Parse(x).Groups).Where(x => !x.Archived && !x.Protected && ClubGovernancePolicy.FinancialDuty(x.PermissionCodes))
            .SelectMany(x => x.Assignments).Select(x => x.UserId).Concat(members.Where(x => x.Role == ClubMemberRoles.Treasurer).Select(x => x.UserId)).ToHashSet();
        var now = Now(http);
        var viceCandidates = appointments.Where(x => x.From <= now && now < x.Until && members.Any(m => m.Id == x.MembershipId && m.UserId == x.UserId)
            && !treasury.Contains(x.UserId)).Select(x => x.UserId).Distinct().ToArray();
        var candidates = viceCandidates.Concat(owner is null ? [] : new[] { owner.ManagerUserId }).Distinct().Order().ToArray();
        var eligibility = new List<EligibleRosterStudent>();
        foreach (var candidate in candidates)
        {
            if (!active.Contains(candidate)) continue;
            var current = await roster.LookupAsync(new(proof.Current.SemesterId, club.CampusCode, UserId: candidate), ct);
            Check(current.Availability == "AVAILABLE" && current.Version == proof.Current.Version && current.RevisionId == proof.Current.RevisionId,
                409, "ROSTER_CHANGED", "The current roster changed during preview. Reload before continuing.");
            if (current.Items.SingleOrDefault(x => x.UserId == candidate) is { Eligible: true } eligible) eligibility.Add(eligible);
        }
        var activeOtherOwners = await db.ClubManagerAssignments.AsNoTracking().Where(x => x.IsActive && x.ClubId != club.Id && viceCandidates.Contains(x.ManagerUserId))
            .Select(x => x.ManagerUserId).ToArrayAsync(ct);
        var ownerActive = owner is not null && eligibility.Any(x => x.UserId == owner.ManagerUserId);
        var successors = viceCandidates.Where(x => eligibility.Any(e => e.UserId == x) && !activeOtherOwners.Contains(x)).Distinct().ToArray();
        // Ambiguous leadership is a review problem, never an arbitrary array-order promotion.
        Check(ownerActive || successors.Length <= 1, 409, "AMBIGUOUS_VICE_SUCCESSION", "Resolve multiple eligible vice appointments before rollover.");
        var successor = !ownerActive && successors.Length == 1 ? (int?)successors[0] : null;
        var action = ownerActive ? "RETAIN_OWNER" : successor.HasValue ? "PROMOTE_VICE" : "PAUSE";
        var result = members.Select(x => new RolloverMember(x.Id, x.UserId, x.FullName, x.ConcurrencyToken,
            oldActive.Contains(x.UserId), active.Contains(x.UserId), !oldActive.Contains(x.UserId) && !active.Contains(x.UserId))).ToArray();
        var fingerprint = Digest(new { club.Id, club.ConcurrencyToken, club.IsActive, club.PausedAtUtc, proof, owner, appointments, terms, configurations, members = result, eligibility, activeOtherOwners });
        return new(club.Id, club.Name, club.CampusCode, club.ConcurrencyToken, proof, result, owner?.ManagerUserId, successor,
            eligibility.SingleOrDefault(x => x.UserId == successor)?.FullName, action, fingerprint);
    }

    internal static async Task Apply(RolloverPlan plan, Club club, string reason, Guid transitionId, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var actor = http.User.GetUserId(); var now = Now(http);
        Check(actor != plan.SuccessorId && actor != plan.PreviousOwnerId, 403, "INDEPENDENT_ROLLOVER_REQUIRED", "The current or successor owner cannot authorize this transition.");
        var endingIds = plan.Members.Where(x => x.WillEnd).Select(x => x.Id).ToArray();
        var endingUsers = plan.Members.Where(x => x.WillEnd).Select(x => x.UserId).ToArray();
        var ending = await db.ClubMemberships.Where(x => endingIds.Contains(x.Id)).ToArrayAsync(ct);
        foreach (var member in ending)
        {
            member.Status = ClubMembershipStatuses.Inactive; member.IsDeleted = true; member.DeletedAtUtc = now; member.DeletedByUserId = actor; member.TreasurerSlot = null;
        }
        var owner = await db.ClubManagerAssignments.SingleOrDefaultAsync(x => x.ClubId == club.Id && x.IsActive, ct);
        if (plan.LeadershipAction != "RETAIN_OWNER" && owner is not null) { owner.IsActive = false; owner.EndedAtUtc = now; }
        var appointments = await db.Set<ClubViceAppointment>().Where(x => x.ClubId == club.Id && x.Status == "APPROVED").ToArrayAsync(ct);
        foreach (var vice in appointments.Where(x => endingUsers.Contains(x.UserId) || x.UserId == plan.SuccessorId || !plan.Rosters.Current.ActiveUserIds.Contains(x.UserId)))
        {
            vice.Status = vice.UserId == plan.SuccessorId ? "SUPERSEDED" : "REVOKED"; vice.Version = Guid.NewGuid();
            db.Add(new ClubGovernanceLeadershipEvent { AppointmentId = vice.Id, ActorId = actor, Action = "ROLLOVER_" + vice.Status, Reason = reason, At = now, SnapshotJson = Json(vice) });
        }
        club.ConcurrencyToken = Guid.NewGuid();
        if (plan.LeadershipAction == "PAUSE") { club.IsActive = false; club.IsRecruiting = false; club.PausedAtUtc = now; club.PausedReason = reason; }
        // Persist departures before inserting a successor, preserving filtered unique ownership indexes.
        await db.SaveChangesAsync(ct);
        foreach (var member in ending)
        {
            var before = plan.Members.Single(x => x.Id == member.Id);
            db.MembershipActions.Add(new ClubMembershipAction { MembershipId = member.Id, ActorUserId = actor,
                Action = "ROSTER_TWO_SEMESTER_INACTIVITY", PreviousStatus = ClubMembershipStatuses.Approved, Status = member.Status,
                PreviousVersion = before.Version, Version = member.ConcurrencyToken, OccurredAtUtc = now });
        }
        if (plan.SuccessorId.HasValue) db.ClubManagerAssignments.Add(new ClubManagerAssignment { ClubId = club.Id,
            ManagerUserId = plan.SuccessorId.Value, ManagerName = plan.SuccessorName ?? "", AssignedAtUtc = now });
        await SnapshotGovernance(plan, club, reason, db, http, ct);
        db.Add(new ClubSemesterTransition { Id = transitionId, ClubId = club.Id, TargetSemesterKey = plan.Rosters.Current.SemesterKey,
            FromSemesterId = plan.Rosters.Previous.SemesterId, ToSemesterId = plan.Rosters.Current.SemesterId, ActorId = actor,
            CommittedAtUtc = now, Reason = reason, SnapshotJson = Json(plan) });
        ClubGovernanceAudit.Record(db, club.Id, "ROSTER", "SEMESTER_ROLLOVER", reason, new { transitionId, plan }, http);
        var affected = plan.Members.Select(x => x.UserId).Concat(plan.PreviousOwnerId is { } previous ? [previous] : []).Distinct().ToArray();
        db.AddOutboxMessage(new ClubAccessInvalidatedEvent(Guid.NewGuid(), now, club.Id, affected), EventRoutingKeys.ClubAccessInvalidated);
        if (plan.LeadershipAction == "PAUSE")
            db.AddOutboxMessage(new ClubPausedEvent(transitionId, now, club.Id, club.CampusCode, actor, reason), ExperienceRoutingKeys.ClubPaused);
        if (affected.Length > 0) db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), now, club.Id, affected,
            "CLUB_SEMESTER_ROLLOVER", plan.LeadershipAction == "PAUSE" ? "CLB tạm dừng sau chuyển kỳ" : "CLB đã cập nhật tư cách thành viên và lãnh đạo học kỳ mới", "/my-clubs"), ExperienceRoutingKeys.Notification);
    }

    private static async Task SnapshotGovernance(RolloverPlan plan, Club club, string reason, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var oldTerm = await db.Set<ClubGovernanceTerm>().SingleOrDefaultAsync(x => x.ClubId == club.Id && x.SemesterId == plan.Rosters.Previous.SemesterKey, ct);
        GovernanceConfiguration? old = null;
        if (oldTerm is not null)
        {
            var revision = await db.Set<ClubGovernanceRevision>().AsNoTracking().SingleAsync(x => x.Id == oldTerm.RevisionId, ct);
            old = ClubGovernancePolicy.Parse(revision);
            var number = (await db.Set<ClubGovernanceReport>().Where(x => x.TermId == oldTerm.Id).Select(x => (int?)x.Number).MaxAsync(ct) ?? 0) + 1;
            db.Add(new ClubGovernanceReport { TermId = oldTerm.Id, Number = number, SourceRevisionId = revision.Id, ActorId = http.User.GetUserId(), At = Now(http),
                Reason = reason, SnapshotJson = Json(new { configuration = old, members = plan.Members, previousOwnerId = plan.PreviousOwnerId }), LeadershipDigest = Digest(new { plan.PreviousOwnerId, plan.SuccessorId }) });
        }
        var target = plan.Rosters.Current;
        var term = await db.Set<ClubGovernanceTerm>().SingleOrDefaultAsync(x => x.ClubId == club.Id && x.SemesterId == target.SemesterKey, ct);
        GovernanceConfiguration before;
        if (term is null)
        {
            term = new ClubGovernanceTerm { ClubId = club.Id, SemesterId = target.SemesterKey }; db.Add(term);
            before = new(target.SemesterKey, target.SemesterId, target.StartsAt, target.EndsAt, []);
        }
        else before = ClubGovernancePolicy.Parse(await db.Set<ClubGovernanceRevision>().AsNoTracking().SingleAsync(x => x.Id == term.RevisionId, ct));
        var source = term.Sequence == 0 ? old : before;
        var groups = source?.Groups ?? ClubGovernancePolicy.Defaults(new(target.SemesterKey, target.SemesterId, target.SemesterId, true, true,
            target.StartsAt, target.EndsAt, target.SemesterId, null, null, "AVAILABLE", "AVAILABLE")).Groups;
        var allowed = plan.Members.Where(x => x.CurrentlyActive && !x.WillEnd).Select(x => x.Id).ToHashSet();
        var after = new GovernanceConfiguration(target.SemesterKey, target.SemesterId, target.StartsAt, target.EndsAt,
            groups.Select(x => x with { Assignments = x.Assignments.Where(a => allowed.Contains(a.MembershipId)).ToArray() }).ToArray());
        await ClubGovernanceEndpoints.Append(term, before, after, "SEMESTER_ROLLOVER", reason, db, http, ct);
    }
}
