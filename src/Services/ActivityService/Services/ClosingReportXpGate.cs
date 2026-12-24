using System.Text.Json;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Services;

internal static class ClosingReportXpGate
{
    internal const string Held = "AwaitingClosingReport";
    private const string Ineligible = "ClosingReportIneligible";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void HoldNewAttendanceEvents(ActivityDbContext db)
    {
        var pending = db.ChangeTracker.Entries<OutboxMessage>().Where(x => x.State == EntityState.Added
            && x.Entity.Status == OutboxMessageStatus.Pending && x.Entity.EventType == ExperienceRoutingKeys.AttendanceVerified)
            .Select(x => x.Entity).ToArray();
        foreach (var row in pending)
        {
            var message = Read(row);
            row.Status = Held;
            db.Add(new ActivityHeldXp { EventId = row.Id, ActivityId = message.Source.ActivityId });
        }
    }

    internal static async Task ReleaseAsync(ClubActivity activity, DateTimeOffset lockedAt,
        ActivityDbContext db, ClubExperienceAuthorityClient clubs, CancellationToken ct)
    {
        var applicationContent = await (from execution in db.Set<ActivityExecution>().AsNoTracking()
            join application in db.Set<ActivityApplication>().AsNoTracking() on execution.ApplicationId equals application.Id
            where execution.ActivityId == activity.Id
            select application.ContentJson).SingleOrDefaultAsync(ct);
        var withoutXp = applicationContent is not null
            && JsonSerializer.Deserialize<ActivityApplicationInput>(applicationContent, Json)?.WithoutXp == true;
        var fixedPlan = string.IsNullOrWhiteSpace(activity.ScoringSnapshotJson) ? null
            : JsonSerializer.Deserialize<ExperienceSourceSnapshot>(activity.ScoringSnapshotJson, Json);
        if (withoutXp || fixedPlan?.UsesFixedActionXp == true && activity.FundingReservationId.HasValue)
        {
            if (!withoutXp) await QueueFixedActionsAsync(activity, fixedPlan!, lockedAt, db, ct);
            var heldEvents = await (from link in db.Set<ActivityHeldXp>()
                join row in db.OutboxMessages on link.EventId equals row.Id
                where link.ActivityId == activity.Id && row.Status == Held
                select row).ToListAsync(ct);
            foreach (var row in heldEvents)
            {
                row.Status = Ineligible;
                row.ConcurrencyToken = Guid.NewGuid();
            }
            return;
        }
        var roles = await db.Set<ActivityFinalRole>().AsNoTracking().Where(x => x.ActivityId == activity.Id)
            .ToDictionaryAsync(x => x.UserId, ct);
        var duties = QueueDuties(activity, lockedAt, roles.Values, db);
        var held = await (from link in db.Set<ActivityHeldXp>()
            join row in db.OutboxMessages on link.EventId equals row.Id
            where link.ActivityId == activity.Id && row.Status == Held
            select row).ToListAsync(ct);
        if (held.Count == 0) return;

        var events = held.Select(row => (Row: row, Message: Read(row))).ToArray();
        var attendanceIds = events.Select(x => x.Message.AttendanceId).Distinct().ToArray();
        var verified = await db.ActivityAttendances.AsNoTracking()
            .Where(x => x.ActivityId == activity.Id && attendanceIds.Contains(x.Id) && x.VerificationStatus == "VERIFIED")
            .Select(x => new { x.Id, x.UserId, x.SessionId }).ToDictionaryAsync(x => x.Id, ct);
        var members = new HashSet<int>();
        if (activity.ClubId > 0)
            foreach (var batch in events.Select(x => x.Message.UserId).Distinct().Chunk(200))
                members.UnionWith(await clubs.MembersAtAsync(activity.ClubId, activity.StartTimeUtc, batch, ct));

        var candidateKeys = new HashSet<(int UserId, string SourceKey)>();
        foreach (var (row, message) in events)
        {
            var eligible = verified.TryGetValue(message.AttendanceId, out var attendance)
                && attendance.UserId == message.UserId && attendance.SessionId == message.Source.SessionId
                && message.Source.ClubId == activity.ClubId && message.OccurredAtUtc <= lockedAt
                && roles.TryGetValue(message.UserId, out var role) && role.ConfirmedAtUtc <= lockedAt
                && !duties.Contains(message.UserId);
            row.Status = eligible ? OutboxMessageStatus.Pending : Ineligible;
            if (eligible)
            {
                row.Payload = JsonSerializer.Serialize(message with
                {
                    ClosingReportAuthorized = true,
                    ClosingReportReviewRole = members.Contains(message.UserId) || roles[message.UserId].Role != "PARTICIPANT"
                        ? roles[message.UserId].Role : null
                }, Json);
                var sourceKey = $"CLUB:{activity.Id}:SESSION:{message.Source.SessionId}";
                if (activity.FundingReservationId.HasValue && candidateKeys.Add((message.UserId, sourceKey)))
                    db.Add(new ActivityFundingCandidate { ActivityId = activity.Id, UserId = message.UserId, SourceKey = sourceKey });
            }
            row.ConcurrencyToken = Guid.NewGuid();
        }
    }

    internal static async Task<decimal?> PreviewFixedActionPointsAsync(ClubActivity activity, DateTimeOffset cutoff,
        ActivityDbContext db, CancellationToken ct)
    {
        if (!activity.FundingReservationId.HasValue || string.IsNullOrWhiteSpace(activity.ScoringSnapshotJson)
            || JsonSerializer.Deserialize<ExperienceSourceSnapshot>(activity.ScoringSnapshotJson, Json)?.UsesFixedActionXp != true)
            return null;

        var awards = await FixedActionAwardsAsync(activity.Id, cutoff, db, ct);
        return awards.Sum(award => award.Points);
    }

    private sealed record FixedActionAward(int RuleId, string? Name, decimal Points, int UserId, int SessionId);

    private static async Task<List<FixedActionAward>> FixedActionAwardsAsync(int activityId, DateTimeOffset cutoff,
        ActivityDbContext db, CancellationToken ct)
    {
        var rules = await db.Set<ActivityActionRule>().AsNoTracking().Where(x => x.ActivityId == activityId).ToArrayAsync(ct);
        var attendance = await db.ActivityAttendances.AsNoTracking()
            .Where(x => x.ActivityId == activityId && x.VerificationStatus == "VERIFIED"
                && (x.Status == AttendanceStatuses.Present || x.Status == AttendanceStatuses.Late)
                && !db.Set<ActivitySession>().Any(session => session.Id == x.SessionId && session.Status == "CANCELLED"))
            .OrderBy(x => x.Id).Select(x => new { x.UserId, SessionId = x.SessionId ?? 0, x.CheckedInAtUtc }).ToArrayAsync(ct);
        var completions = await (from work in db.Set<ActivityActionCompletion>().AsNoTracking()
            join assignment in db.Set<ActivityStaffAssignment>() on work.AssignmentId equals assignment.Id
            where work.ActivityId == activityId && work.Status == "VERIFIED"
                && assignment.Status != "REMOVED" && assignment.UserId == work.UserId
            select new { work.ActionRuleId, work.UserId, work.VerifiedAt }).ToArrayAsync(ct);
        var awards = new List<FixedActionAward>();
        foreach (var rule in rules)
        {
            var definition = JsonSerializer.Deserialize<ActivityActionInput>(rule.DefinitionJson, Json)!;
            if (definition.BasePoints <= 0) continue;
            var candidates = definition.VerificationMethod == "ATTENDANCE"
                ? attendance.Where(x => x.CheckedInAtUtc <= cutoff).Select(x => (x.UserId, x.SessionId))
                : completions.Where(x => x.ActionRuleId == rule.Id && x.VerifiedAt <= cutoff).OrderBy(x => x.VerifiedAt).ThenBy(x => x.UserId)
                    .Select(x => (x.UserId, SessionId: 0));
            var uniqueCandidates = candidates.DistinctBy(x => x.UserId);
            if (definition.HasPeopleLimit == true)
                uniqueCandidates = uniqueCandidates.Take(definition.ExpectedPeople);

            awards.AddRange(uniqueCandidates.Select(candidate => new FixedActionAward(
                rule.Id, definition.Name, definition.BasePoints, candidate.UserId, candidate.SessionId)));
        }
        return awards;
    }

    private static async Task QueueFixedActionsAsync(ClubActivity activity, ExperienceSourceSnapshot blueprint,
        DateTimeOffset lockedAt, ActivityDbContext db, CancellationToken ct)
    {
        var awards = await FixedActionAwardsAsync(activity.Id, lockedAt, db, ct);
        foreach (var award in awards)
        {
            var source = blueprint with
            {
                ActivityId = activity.Id, ActivityVersion = activity.Version, SessionId = award.SessionId,
                Title = award.Name!, Status = "CLOSED", FixedRawPoints = award.Points, ActionRuleId = award.RuleId
            };
            db.Add(new ActivityFundingCandidate { ActivityId = activity.Id, UserId = award.UserId, SourceKey = $"closing-action:{activity.Id}:{award.RuleId}" });
            db.AddOutboxMessage(new ClosingDutyXpEvent(Guid.NewGuid(), lockedAt, award.UserId, "ACTION", source),
                ExperienceRoutingKeys.ClosingDutyXp);
        }
    }

    private static HashSet<int> QueueDuties(ClubActivity activity, DateTimeOffset lockedAt, IEnumerable<ActivityFinalRole> roles, ActivityDbContext db)
    {
        var queued = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(activity.ScoringSnapshotJson)) return queued;
        var blueprint = JsonSerializer.Deserialize<ExperienceSourceSnapshot>(activity.ScoringSnapshotJson, Json);
        if (blueprint is null) return queued;
        var source = blueprint with
        {
            ActivityId = activity.Id, ClubId = activity.ClubId, ActivityVersion = activity.Version, SessionId = 0,
            StartTimeUtc = activity.StartTimeUtc, EndTimeUtc = activity.EndTimeUtc, Title = activity.Title, Status = "CLOSED"
        };
        foreach (var role in roles.Where(x => x.ConfirmedAtUtc <= lockedAt && x.Role is "STAFF" or "HOST"))
        {
            if (activity.FundingReservationId.HasValue)
                db.Add(new ActivityFundingCandidate { ActivityId = activity.Id, UserId = role.UserId, SourceKey = $"closing-duty:{activity.Id}" });
            db.AddOutboxMessage(new ClosingDutyXpEvent(Guid.NewGuid(), lockedAt, role.UserId, role.Role, source),
                ExperienceRoutingKeys.ClosingDutyXp);
            queued.Add(role.UserId);
        }
        return queued;
    }

    private static AttendanceVerifiedEvent Read(OutboxMessage row) =>
        JsonSerializer.Deserialize<AttendanceVerifiedEvent>(row.Payload, Json)
        ?? throw new InvalidOperationException("An attendance XP event has no payload.");
}
