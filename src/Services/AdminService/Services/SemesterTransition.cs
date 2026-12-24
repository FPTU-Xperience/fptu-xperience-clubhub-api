using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using AdminService.Auditing;
using AdminService.Data;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Services;

internal sealed class SemesterTransition(AdminDbContext db, SemesterTransitionClient client, IConfiguration configuration, TimeProvider clock)
{
    internal const string ReminderAction = "SEMESTER_PREPARATION_NOTIFIED";
    internal const string ReviewedAction = "SEMESTER_PREPARATION_REVIEWED";
    internal const string StartedAction = "SEMESTER_AUTO_STARTED";
    internal const string TargetPath = "/ctsv/semesters?view=rollover";
    internal const int PreparationDays = 14;
    internal string Campus => configuration["SemesterTransition:Campus"] ?? CampusCodes.HoChiMinh;
    private string EnvironmentName => configuration["Experience:Environment"] ?? "PROJECT";

    internal async Task Sweep(CancellationToken ct)
    {
        if (!CampusCodes.FiveCampuses.Contains(Campus)) throw new InvalidOperationException("Invalid semester transition campus.");
        var now = clock.GetUtcNow();
        var semesters = await db.Semesters.AsNoTracking().ToListAsync(ct);
        var pending = semesters.Where(row => !row.IsActive && row.StartDate is { } starts && row.EndDate is { } ends &&
            ends >= now && ends > starts && starts <= now.AddDays(PreparationDays)).OrderByDescending(row => row.StartDate).ToArray();
        var due = pending.FirstOrDefault(row => row.StartDate <= now);
        if (due is not null && !semesters.Any(row => row.IsActive && row.StartDate >= due.StartDate && row.EndDate >= now))
            await Start(due, now, ct);

        foreach (var semester in pending.Where(row => row.StartDate > now))
            await Remind(semester, now, ct);
    }

    private async Task Remind(Semester semester, DateTimeOffset now, CancellationToken ct)
    {
        var key = Key(semester);
        if (await HasAudit(ReminderAction, key, ct)) return;
        var recipients = await client.Recipients(Campus, ct);
        if (recipients.Length == 0) return;

        await Transaction(async () =>
        {
            if (await HasAudit(ReminderAction, key, ct)) return;
            db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), now, 0, recipients,
                "SEMESTER_TRANSITION_PREPARATION",
                $"Cần cập nhật dữ liệu kỳ {semester.SemesterCode} trước {semester.StartDate:dd/MM/yyyy}: danh sách sinh viên, chính sách điểm, quỹ điểm và hạn báo cáo.",
                TargetPath), ExperienceRoutingKeys.Notification);
            Audit(ReminderAction, semester, now, "SYSTEM", new { campus = Campus, recipients = recipients.Length.ToString() });
        }, ct);
    }

    private async Task Start(Semester scheduled, DateTimeOffset now, CancellationToken ct)
    {
        var previous = await Previous(scheduled, ct);
        if (await client.Deadline(scheduled.SemesterCode, ct) is null)
        {
            var previousDeadline = previous is null ? null : await client.Deadline(previous.SemesterCode, ct);
            var end = DateOnly.FromDateTime(scheduled.EndDate!.Value.Date);
            var offset = previousDeadline is not null && previous!.EndDate is { } oldEnd
                ? previousDeadline.DueDate.DayNumber - DateOnly.FromDateTime(oldEnd.Date).DayNumber : 0;
            await client.EnsureDeadline(scheduled.SemesterCode, end.AddDays(offset), ct);
        }

        await Transaction(async () =>
        {
            var term = await db.Semesters.SingleAsync(row => row.Id == scheduled.Id, ct);
            if (term.IsActive || term.StartDate != scheduled.StartDate || term.EndDate != scheduled.EndDate ||
                term.StartDate > now || term.EndDate < now) return;
            var semesters = await db.Semesters.ToListAsync(ct);
            if (semesters.Any(row => row.Id != term.Id && row.StartDate >= term.StartDate &&
                row.StartDate <= now && row.EndDate >= now && (row.StartDate > term.StartDate || row.IsActive))) return;

            var fallback = new List<string>();
            if (!await HasRoster(term.Id, ct))
            {
                await CarryRoster(previous, term, now, ct);
                fallback.Add("roster");
            }
            if (await CarryPolicies(previous, term, now, ct)) fallback.Add("policies");
            if (!await HasFunding(term.SemesterCode, ct))
            {
                await OpenCampusFunding(previous, term, now, ct);
                fallback.Add("funding");
            }

            foreach (var outgoing in semesters.Where(row => row.IsActive))
            {
                outgoing.IsActive = false;
                outgoing.UpdatedAtUtc = now;
            }
            foreach (var benchmark in await db.SemesterBenchmarkConfigs.Where(row => row.IsActive ||
                (row.SemesterCode == term.SemesterCode && row.Environment == EnvironmentName && row.ApprovalStatus == "APPROVED")).ToListAsync(ct))
                benchmark.IsActive = benchmark.SemesterCode == term.SemesterCode && benchmark.Environment == EnvironmentName &&
                    benchmark.ApprovalStatus == "APPROVED";
            foreach (var benchmark in db.Set<SemesterBenchmarkConfig>().Local.Where(row =>
                row.SemesterCode == term.SemesterCode && row.Environment == EnvironmentName && row.ApprovalStatus == "APPROVED"))
                benchmark.IsActive = true;
            term.IsActive = true;
            term.UpdatedAtUtc = now;
            Audit(StartedAction, term, now, "SYSTEM", new { campus = Campus, source = previous?.SemesterCode, fallback = string.Join(",", fallback) });
        }, ct);
    }

    private async Task CarryRoster(Semester? previous, Semester target, DateTimeOffset now, CancellationToken ct)
    {
        var source = previous is null ? null : await db.Set<SemesterRoster>().AsNoTracking().SingleOrDefaultAsync(
            row => row.SemesterId == previous.Id && row.CampusCode == Campus, ct);
        if (source is null) throw new InvalidOperationException("No previous roster is available for rollover.");
        var version = Guid.NewGuid();
        var roster = new SemesterRoster { SemesterId = target.Id, CampusCode = Campus, Version = version, RevisionId = Guid.NewGuid() };
        db.Add(roster);
        db.Add(new SemesterRosterRevision { Id = roster.RevisionId, RosterId = roster.Id, Version = version,
            Source = "CARRY_FORWARD", SourceRevisionId = source.RevisionId, ActorId = 0, ImportedAt = now });
        var rows = await db.Set<SemesterRosterRow>().AsNoTracking().Where(row => row.RevisionId == source.RevisionId).ToArrayAsync(ct);
        db.AddRange(rows.Select(row => new SemesterRosterRow { RevisionId = roster.RevisionId, UserId = row.UserId,
            CampusCode = Campus, Email = row.Email, StudentCode = row.StudentCode, Active = row.Active }));
    }

    private async Task<bool> CarryPolicies(Semester? previous, Semester target, DateTimeOffset now, CancellationToken ct)
    {
        var effective = await EffectivePolicyScopes(target.SemesterCode, now, ct);
        var missing = new[] { "PERIOD", "CUMULATIVE" }.Except(effective).ToArray();
        if (missing.Length == 0) return false;
        if (previous is null) throw new InvalidOperationException("No previous scoring policy term is available.");
        var candidates = await db.ApprovedExperiencePolicies.AsNoTracking().Where(p => p.SemesterId == previous.SemesterCode &&
            p.Environment == EnvironmentName && missing.Contains(p.Scope)).ToListAsync(ct);
        var sourcePolicies = candidates.Where(p => p.ApprovedAt <= now && (p.EffectiveAt ?? p.ApprovedAt) <= now)
            .OrderByDescending(p => p.EffectiveAt ?? p.ApprovedAt).ThenByDescending(p => p.ApprovedAt);
        var benchmarks = new Dictionary<Guid, SemesterBenchmarkConfig>();
        foreach (var scope in missing)
        {
            var source = sourcePolicies.FirstOrDefault(row => row.Scope == scope)
                ?? throw new InvalidOperationException($"No previous {scope} policy is available.");
            if (!benchmarks.TryGetValue(source.BenchmarkId, out var benchmark))
            {
                var old = await db.SemesterBenchmarkConfigs.AsNoTracking().SingleAsync(row => row.Id == source.BenchmarkId, ct);
                benchmark = (SemesterBenchmarkConfig)db.Entry(old).CurrentValues.ToObject();
                benchmark.Id = Guid.NewGuid();
                benchmark.Version = Guid.NewGuid();
                benchmark.SemesterCode = target.SemesterCode;
                benchmark.AcademicYear = target.AcademicYear;
                benchmark.IsActive = true;
                benchmark.IsLocked = false;
                benchmark.LockedAtUtc = null;
                benchmark.LockedByName = null;
                benchmark.LockedByUserId = null;
                benchmark.CreatedAtUtc = now;
                benchmark.ApprovedAt = now;
                benchmark.CreatedByUserId = benchmark.ApprovedByUserId = 0;
                benchmark.CreatedByName = "Hệ thống";
                benchmark.ApprovalStatus = "APPROVED";
                benchmark.ApprovalBasis = $"Kế thừa khi chuyển kỳ từ {previous.SemesterCode}.";
                db.Add(benchmark);
                benchmarks.Add(source.BenchmarkId, benchmark);
            }
            var copy = new ApprovedExperiencePolicy { BenchmarkId = benchmark.Id, SemesterId = target.SemesterCode,
                Environment = EnvironmentName, Scope = scope, ApprovedAt = now, ApprovedBy = 0,
                EffectiveAt = target.StartDate, ApprovalBasis = $"Kế thừa chính sách {source.Id:D} từ {previous.SemesterCode}." };
            var json = JsonNode.Parse(source.SnapshotJson)!.AsObject();
            var policy = json["policy"]!.AsObject();
            policy["policyVersion"] = copy.Id.ToString("D");
            policy["semesterId"] = target.SemesterCode;
            policy["startDate"] = target.StartDate!.Value.ToString("O");
            policy["endDate"] = target.EndDate!.Value.ToString("O");
            json["benchmarkId"] = benchmark.Id.ToString("D");
            json["effectiveAt"] = target.StartDate.Value.ToString("O");
            json["scope"] = scope;
            copy.SnapshotJson = json.ToJsonString();
            db.Add(copy);
        }
        return true;
    }

    private async Task OpenCampusFunding(Semester? previous, Semester target, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Set<RawFundingAccount>().AnyAsync(row => row.SemesterId == target.SemesterCode &&
            row.CampusCode == Campus, ct))
            throw new InvalidOperationException("Existing funding accounts need reconciliation before the shared pool can be opened.");
        var accounts = previous is null ? [] : await db.Set<RawFundingAccount>().AsNoTracking()
            .Where(row => row.SemesterId == previous.SemesterCode && row.CampusCode == Campus).ToArrayAsync(ct);
        if (accounts.Length == 0) throw new InvalidOperationException("No previous raw funding is available for rollover.");
        var opening = accounts.Sum(row => row.Granted);
        db.Add(new RawFundingAccount { ClubId = 0, CampusCode = Campus, SemesterId = target.SemesterCode,
            Granted = opening, Available = opening });
        db.Add(new RawFundingEntry { ClubId = 0, CampusCode = Campus, SemesterId = target.SemesterCode,
            OperationKey = $"semester-rollover:{Campus}:{target.SemesterCode}", Kind = "POOL_TRANSFER_IN",
            GrantedDelta = opening, AvailableDelta = opening, RecordedAt = now,
            Reason = $"Mở quỹ tổng kỳ mới theo mức cấp của {previous!.SemesterCode}." });
    }

    internal async Task<object?> Read(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var terms = await db.Semesters.AsNoTracking().Where(row => !row.IsActive).ToListAsync(ct);
        var semester = terms.Where(row => row.StartDate.HasValue && row.EndDate > now)
            .OrderBy(row => row.StartDate).FirstOrDefault();
        if (semester is null) return null;
        var starts = semester.StartDate!.Value;
        return new
        {
            semester.Id, semester.SemesterCode, semester.Label, campus = Campus, starts, ends = semester.EndDate,
            preparationStarts = starts.AddDays(-PreparationDays),
            phase = now >= starts ? "START_PENDING" : now >= starts.AddDays(-PreparationDays) ? "PREPARATION" : "PLANNED",
            reviewed = await HasAudit(ReviewedAction, Key(semester), ct),
            rosterReady = await HasRoster(semester.Id, ct),
            policyReady = (await EffectivePolicyScopes(semester.SemesterCode, starts, ct)).Length == 2,
            fundingReady = await HasFunding(semester.SemesterCode, ct),
            deadlineReady = await client.Deadline(semester.SemesterCode, ct) is not null,
        };
    }

    internal async Task<bool> Review(Guid id, int actor, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var term = await db.Semesters.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (term?.StartDate is not { } starts || term.IsActive || now < starts.AddDays(-PreparationDays) || now >= starts ||
            !await HasRoster(id, ct) || (await EffectivePolicyScopes(term.SemesterCode, starts, ct)).Length != 2 ||
            !await HasFunding(term.SemesterCode, ct) || await client.Deadline(term.SemesterCode, ct) is null) return false;
        await Transaction(async () =>
        {
            if (!await HasAudit(ReviewedAction, Key(term), ct))
                Audit(ReviewedAction, term, now, actor.ToString(System.Globalization.CultureInfo.InvariantCulture), new { campus = Campus });
        }, ct);
        return true;
    }

    private async Task<Semester?> Previous(Semester term, CancellationToken ct)
    {
        var terms = await db.Semesters.AsNoTracking().ToListAsync(ct);
        return terms.Where(row => row.StartDate < term.StartDate && row.EndDate < term.StartDate)
            .OrderByDescending(row => row.StartDate).ThenBy(row => row.Id).FirstOrDefault();
    }

    private async Task<string[]> EffectivePolicyScopes(string semester, DateTimeOffset at, CancellationToken ct)
    {
        var policies = await db.ApprovedExperiencePolicies.AsNoTracking().Where(row => row.SemesterId == semester &&
            row.Environment == EnvironmentName && (row.Scope == "PERIOD" || row.Scope == "CUMULATIVE"))
            .Select(row => new { row.Scope, row.ApprovedAt, row.EffectiveAt }).ToArrayAsync(ct);
        return policies.Where(row => row.ApprovedAt <= at && (row.EffectiveAt ?? row.ApprovedAt) <= at)
            .Select(row => row.Scope).Distinct().ToArray();
    }

    private Task<bool> HasRoster(Guid semester, CancellationToken ct) => db.Set<SemesterRoster>().AnyAsync(
        row => row.SemesterId == semester && row.CampusCode == Campus, ct);

    private Task<bool> HasFunding(string semester, CancellationToken ct) => db.Set<RawFundingAccount>().AnyAsync(
        row => row.SemesterId == semester && row.CampusCode == Campus && row.ClubId == 0 && row.Granted > 0, ct);

    private string Key(Semester term) => $"{Campus}:{term.Id:D}:{term.StartDate:O}";
    private Task<bool> HasAudit(string action, string key, CancellationToken ct) =>
        db.AuditRecords.AnyAsync(row => row.Action == action && row.ResourceId == key, ct);

    private void Audit(string action, Semester term, DateTimeOffset now, string actor, object metadata) => db.AuditRecords.Add(new AuditRecord
    {
        Id = Guid.NewGuid(), ActorSubjectId = actor, ActorRolesJson = "[]", Action = action, ResourceType = "Semester",
        ResourceId = Key(term), Outcome = AuditOutcomes.Succeeded, CorrelationId = term.Id.ToString("D"),
        TimestampUtc = now, MetadataJson = JsonSerializer.Serialize(metadata),
    });

    private Task Transaction(Func<Task> action, CancellationToken ct) => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await action();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    });
}
