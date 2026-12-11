using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

internal static class ActivityClosingReportEndpoints
{
    private const int DefaultReportDays = 3;
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    internal static void MapActivityClosingReportEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = SafeGroup(app, "/api/activities").WithTags("Activity closing reports");
        routes.MapGet("/closing-policy/{clubId:int}", GetPolicy);
        routes.MapPut("/closing-policy/{clubId:int}", SavePolicy);
        routes.MapGet("/closing-reports", ReviewQueue);
        routes.MapGet("/{activityId:int}/closing-report", Get);
        routes.MapPost("/{activityId:int}/closing-report", Submit);
        routes.MapPost("/{activityId:int}/closing-report/approve", Approve);
        routes.MapPost("/{activityId:int}/closing-report/return", Return);
    }

    private static async Task<IResult> ReviewQueue(string semesterId, int? page, int? pageSize,
        ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var admin = http.User.IsInRole(AuthRoles.Admin);
        Require(admin || http.User.IsInRole(AuthRoles.StudentAffairsAdmin), 403,
            "REVIEW_ACCESS_DENIED", "A CTSV reviewer is required.");
        var actor = http.User.GetUserId();
        var account = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>()
            .GetAsync([actor], ct)).GetValueOrDefault(actor);
        Require(account is { IsActive: true, IsLocked: false }, 403, "ACCOUNT_UNAVAILABLE", "An active account is required.");
        var index = page ?? 1;
        var size = pageSize ?? 20;
        Require(index is >= 1 and <= 100000 && size is >= 1 and <= 100, 400,
            "INVALID_PAGINATION", "Use page >= 1 and pageSize 1–100.");
        var semester = await http.RequestServices.GetRequiredService<SemesterCatalogClient>()
            .ResolveAsync(semesterId.Trim(), http, ct);
        Require(semester is not null, 400, "INVALID_SEMESTER", "Choose an authoritative semester.");

        var query = from report in db.Set<ActivityClosingReport>().AsNoTracking()
                    join activity in db.Activities.AsNoTracking() on report.ActivityId equals activity.Id
                    where activity.Status == ActivityStatuses.Completed && activity.ClubId > 0
                        && activity.SemesterId == semester!.SemesterCode
                    select new
                    {
                        report.ActivityId, activity.ClubId, activity.Title,
                        report.Status, report.SubmittedAtUtc
                    };

        // Match the current campus authority used when opening a closing report.
        var clubIds = await query.Select(row => row.ClubId).Distinct().ToArrayAsync(ct);
        var clubs = http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>();
        var visibleClubs = new Dictionary<int, string>();
        foreach (var batch in clubIds.Chunk(8))
        {
            var authorities = await Task.WhenAll(batch.Select(async id => (Id: id, Club: await clubs.GetAsync(id, null, ct))));
            foreach (var (id, club) in authorities)
            {
                if (club?.ClubId == id && (admin || club.CampusCode == account!.CampusCode))
                    visibleClubs[id] = club.Name;
            }
        }

        var allowedClubIds = visibleClubs.Keys.ToArray();
        var visible = query.Where(row => allowedClubIds.Contains(row.ClubId));
        var total = allowedClubIds.Length == 0 ? 0 : await visible.CountAsync(ct);
        var totalPages = (int)Math.Ceiling(total / (double)size);
        index = Math.Min(index, Math.Max(1, totalPages));
        var rows = total == 0 ? [] : await visible
            .OrderByDescending(row => row.Status == "SUBMITTED")
            .ThenByDescending(row => row.SubmittedAtUtc)
            .ThenByDescending(row => row.ActivityId)
            .Skip((index - 1) * size).Take(size).ToArrayAsync(ct);
        var items = rows.Select(row => new
        {
            row.ActivityId, row.ClubId, clubName = visibleClubs[row.ClubId], row.Title,
            row.Status, row.SubmittedAtUtc
        });
        return Results.Ok(new { items, page = index, pageSize = size, totalItems = total, totalPages });
    }

    private static async Task<IResult> GetPolicy(int clubId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await Authorize(clubId, http, ct);
        Require(scope.Reviewer, 403, "REPORT_POLICY_DENIED", "Current campus review authority is required.");
        var policy = await LatestPolicy(db, scope.Club.CampusCode, ct);
        return Results.Ok(new { scope.Club.CampusCode, reportDays = policy?.ReportDays ?? DefaultReportDays, version = policy?.Id ?? 0 });
    }

    private static async Task<IResult> SavePolicy(int clubId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await Authorize(clubId, http, ct);
        Require(scope.Reviewer, 403, "REPORT_POLICY_DENIED", "Current campus review authority is required.");
        var input = await Body<PolicyInput>(http, ct);
        Require(input.ReportDays is >= 1 and <= 365, 400, "INVALID_REPORT_DAYS", "Enter 1–365 days.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var previous = await LatestPolicy(db, scope.Club.CampusCode, ct);
            Require(input.ExpectedVersion == (previous?.Id ?? 0), 409, "STALE_REPORT_POLICY", "Reload the campus report setting.");
            var policy = new ActivityClosingPolicy
            {
                CampusCode = scope.Club.CampusCode, ReportDays = input.ReportDays,
                UpdatedBy = scope.Account.Id, EffectiveAtUtc = Now(http)
            };
            db.Add(policy);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { policy.CampusCode, policy.ReportDays, version = policy.Id });
        }, ct);
    }

    private static async Task<IResult> Get(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Load(activityId, db, http, ct);
        if (activity.Status != ActivityStatuses.Completed) return Results.Ok(new { available = false });
        var completedAt = await CompletionTime(db, activity, ct);
        var deadline = await Deadline(db, scope.Club.CampusCode, completedAt, ct);
        var report = await db.Set<ActivityClosingReport>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
        var registrations = await db.ActivityParticipants.CountAsync(x => x.ActivityId == activityId, ct);
        var verifiedParticipants = await db.ActivityAttendances.Where(x => x.ActivityId == activityId && x.VerificationStatus == "VERIFIED")
            .Select(x => x.UserId).Distinct().CountAsync(ct);
        var verifiedCompletions = await db.Set<ActivityActionCompletion>().CountAsync(x => x.ActivityId == activityId && x.Status == "VERIFIED", ct);
        var history = await db.SessionAudits.AsNoTracking().Where(x => x.ActivityId == activityId && x.Action.StartsWith("CLOSING_REPORT_"))
            .OrderByDescending(x => x.Id).Take(50).Select(x => new { x.Action, x.ActorId, x.Version, x.CreatedAtUtc, x.SnapshotJson }).ToListAsync(ct);
        var objectives = await ApprovedObjectives(activityId, db, ct);
        var submission = history.FirstOrDefault(x => x.Action is "CLOSING_REPORT_SUBMIT" or "CLOSING_REPORT_RESUBMIT");
        var results = ReadObjectiveResults(submission?.SnapshotJson);
        var now = Now(http);
        var proposed = report?.Status != "APPROVED"
            ? await ClosingReportXpGate.PreviewFixedActionPointsAsync(activity, now < deadline ? now : deadline, db, ct)
            : null;
        return Results.Ok(new
        {
            available = true, completedAtUtc = completedAt, deadlineUtc = deadline,
            activity.FundingReservationId,
            xpProposal = proposed.HasValue && activity.RawBudget is decimal budget
                ? new { budget, proposed = proposed.Value, shortfall = Math.Max(0, proposed.Value - budget) }
                : null,
            isOverdue = (report?.SubmittedAtUtc ?? Now(http)) >= deadline,
            canSubmit = scope.Manager && (report is null || report.Status == "RETURNED"),
            canReturn = scope.Reviewer && report is { Status: "SUBMITTED" } && report.SubmittedBy != scope.Account.Id,
            canApprove = scope.Reviewer && report is { Status: "SUBMITTED" }
                && report.SubmittedBy != scope.Account.Id && report.SubmittedAtUtc < deadline,
            objectives,
            report = report is null ? null : Response(report, results),
            history,
            totals = new { registrations, verifiedParticipants, verifiedCompletions }
        });
    }

    private static async Task<IResult> Submit(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Load(activityId, db, http, ct);
        Manager(scope);
        var input = await Body<ReportInput>(http, ct);
        var summary = input.Summary?.Trim();
        var improvements = input.Improvements?.Trim() ?? "";
        Require(summary is { Length: > 0 and <= 4000 } && improvements.Length <= 4000,
            400, "INVALID_CLOSING_REPORT", "Provide a summary and use at most 4000 characters per field.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await db.Entry(activity).ReloadAsync(ct);
            Require(activity.Status == ActivityStatuses.Completed, 409, "ACTIVITY_NOT_COMPLETED", "Complete the activity before submitting a closing report.");
            Manager(await CampusActivityEndpoints.OrganizerScope(activity, db, http, ct, activity.Status == ActivityStatuses.Completed));
            var report = await db.Set<ActivityClosingReport>().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            Require(report is null ? input.ExpectedVersion is null : report.Status == "RETURNED" && report.Version == input.ExpectedVersion,
                409, "CLOSING_REPORT_LOCKED", "Reload the report; only a returned version can be resubmitted.");
            var resubmission = report is not null;
            var objectives = await ApprovedObjectives(activityId, db, ct);
            var achieved = (input.AchievedObjectiveIndexes ?? []).ToHashSet();
            Require(achieved.All(index => index >= 0 && index < objectives.Length), 400, "INVALID_OBJECTIVE_RESULTS",
                "Chọn kết quả từ danh sách mục tiêu đã được duyệt.");
            var results = objectives.Select((text, index) => new ClosingObjectiveResult(text, achieved.Contains(index))).ToArray();
            if (report is null)
            {
                report = new ActivityClosingReport { ActivityId = activityId, SubmittedAtUtc = Now(http) };
                db.Add(report);
            }
            // Preserve the first submission time: a staff-requested correction does not
            // turn an on-time submission into a late report or reopen final-role changes.
            report.Version = Guid.NewGuid(); report.Status = "SUBMITTED";
            report.Summary = summary!; report.Improvements = improvements; report.SubmittedBy = scope.Account.Id;
            report.ReviewedBy = null; report.ReviewedAtUtc = null; report.ReviewNote = null;
            Audit(db, report, resubmission ? "CLOSING_REPORT_RESUBMIT" : "CLOSING_REPORT_SUBMIT", http, results);
            return Results.Ok(Response(report, results));
        }, ct);
    }

    private static async Task<IResult> Approve(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Load(activityId, db, http, ct);
        Require(scope.Reviewer, 403, "REPORT_REVIEW_DENIED", "Current campus review authority is required.");
        var input = await Body<ApproveInput>(http, ct);
        var note = input.Note?.Trim();
        Require((note?.Length ?? 0) <= 2000, 400, "INVALID_REVIEW_NOTE", "Use at most 2000 characters.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var current = await CampusActivityEndpoints.OrganizerScope(activity, db, http, ct, activity.Status == ActivityStatuses.Completed);
            Require(current.Reviewer, 403, "REPORT_REVIEW_DENIED", "Current campus review authority is required.");
            await db.Entry(activity).ReloadAsync(ct);
            Require(activity.Status == ActivityStatuses.Completed, 409, "ACTIVITY_NOT_COMPLETED", "The activity must remain completed.");
            var report = await db.Set<ActivityClosingReport>().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            if (report is null) return Results.NotFound();
            Require(report.SubmittedBy != current.Account.Id, 403, "INDEPENDENT_REVIEW_REQUIRED", "The submitter cannot approve the report.");
            Require(report.Status == "SUBMITTED" && report.Version == input.ExpectedVersion,
                409, "CLOSING_REPORT_LOCKED", "The report was already approved or its version changed.");
            var completedAt = await CompletionTime(db, activity, ct);
            var deadline = await Deadline(db, scope.Club.CampusCode, completedAt, ct);
            Require(report.SubmittedAtUtc < deadline, 409, "CLOSING_REPORT_SUBMITTED_LATE",
                "Only a report submitted before the deadline can be approved.");
            report.Status = "APPROVED";
            report.Version = Guid.NewGuid();
            report.ReviewedBy = scope.Account.Id;
            report.ReviewedAtUtc = Now(http);
            report.ReviewNote = note;
            var results = await LatestObjectiveResults(activityId, db, ct);
            Audit(db, report, "CLOSING_REPORT_APPROVE", http, results);
            await ClosingReportXpGate.ReleaseAsync(activity,
                report.ReviewedAtUtc.Value < deadline ? report.ReviewedAtUtc.Value : deadline, db,
                http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>(), ct);
            await ActivityCertificateEndpoints.IssueAsync(activity, report.ReviewedAtUtc.Value, db, ct);
            return Results.Ok(Response(report, results));
        }, ct);
    }

    private static async Task<IResult> Return(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var (activity, scope) = await Load(activityId, db, http, ct);
        Require(scope.Reviewer, 403, "REPORT_REVIEW_DENIED", "Current campus review authority is required.");
        var input = await Body<ApproveInput>(http, ct);
        var note = input.Note?.Trim();
        Require(note is { Length: >= 5 and <= 2000 }, 400, "REVIEW_REASON_REQUIRED", "Provide a correction reason of 5–2000 characters.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var current = await CampusActivityEndpoints.OrganizerScope(activity, db, http, ct, activity.Status == ActivityStatuses.Completed);
            Require(current.Reviewer, 403, "REPORT_REVIEW_DENIED", "Current campus review authority is required.");
            await db.Entry(activity).ReloadAsync(ct);
            Require(activity.Status == ActivityStatuses.Completed, 409, "ACTIVITY_NOT_COMPLETED", "The activity must remain completed.");
            var report = await db.Set<ActivityClosingReport>().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            Require(report is not null, 404, "CLOSING_REPORT_NOT_FOUND", "Submit a report first.");
            Require(report!.SubmittedBy != current.Account.Id, 403, "INDEPENDENT_REVIEW_REQUIRED", "The submitter cannot review the report.");
            Require(report.Status == "SUBMITTED" && report.Version == input.ExpectedVersion,
                409, "CLOSING_REPORT_LOCKED", "Reload the submitted report version.");
            report.Status = "RETURNED"; report.Version = Guid.NewGuid();
            report.ReviewedBy = current.Account.Id; report.ReviewedAtUtc = Now(http); report.ReviewNote = note;
            var results = await LatestObjectiveResults(activityId, db, ct);
            Audit(db, report, "CLOSING_REPORT_RETURN", http, results);
            return Results.Ok(Response(report, results));
        }, ct);
    }

    private static async Task<string[]> ApprovedObjectives(int activityId, ActivityDbContext db, CancellationToken ct)
    {
        var content = await (from execution in db.Set<ActivityExecution>()
            join application in db.Set<ActivityApplication>() on execution.ApplicationId equals application.Id
            where execution.ActivityId == activityId && application.Status == "APPROVED"
            select application.ContentJson).SingleOrDefaultAsync(ct);
        if (content is null) return [];
        var plan = System.Text.Json.JsonSerializer.Deserialize<ActivityService.Contracts.ActivityApplicationInput>(content, Json)!;
        return plan.Objectives?.ToArray() ?? (string.IsNullOrWhiteSpace(plan.Objective) ? [] : [plan.Objective]);
    }

    private static async Task<ClosingObjectiveResult[]> LatestObjectiveResults(int activityId, ActivityDbContext db, CancellationToken ct) =>
        ReadObjectiveResults(await db.SessionAudits.AsNoTracking()
            .Where(x => x.ActivityId == activityId && (x.Action == "CLOSING_REPORT_SUBMIT" || x.Action == "CLOSING_REPORT_RESUBMIT"))
            .OrderByDescending(x => x.Id).Select(x => x.SnapshotJson).FirstOrDefaultAsync(ct));

    private static ClosingObjectiveResult[] ReadObjectiveResults(string? snapshot) => snapshot is null ? []
        : System.Text.Json.JsonSerializer.Deserialize<ClosingObjectiveSnapshot>(snapshot, Json)?.Objectives ?? [];

    private static void Audit(ActivityDbContext db, ActivityClosingReport report, string action, HttpContext http,
        IReadOnlyList<ClosingObjectiveResult>? objectives = null) =>
        db.SessionAudits.Add(new ActivitySessionAudit
        {
            ActivityId = report.ActivityId, Action = action, ActorId = http.User.GetUserId(),
            Version = report.Version, CreatedAtUtc = Now(http),
            SnapshotJson = System.Text.Json.JsonSerializer.Serialize(Response(report, objectives), Json)
        });

    internal static async Task<DateTimeOffset> CompletionTime(ActivityDbContext db, ClubActivity activity, CancellationToken ct)
    {
        var completion = await db.SessionAudits.AsNoTracking()
            .Where(x => x.ActivityId == activity.Id && x.SessionId == null && (x.Action == "COMPLETE" || x.Action == "AUTO_COMPLETE"))
            .OrderByDescending(x => x.Id).Select(x => (DateTimeOffset?)x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        return completion ?? activity.UpdatedAtUtc;
    }

    internal static async Task<DateTimeOffset> Deadline(ActivityDbContext db, string campusCode, DateTimeOffset completedAt, CancellationToken ct)
    {
        var history = await db.Set<ActivityClosingPolicy>().AsNoTracking().Where(x => x.CampusCode == campusCode)
            .OrderByDescending(x => x.Id).ToListAsync(ct);
        var days = history.FirstOrDefault(x => x.EffectiveAtUtc <= completedAt)?.ReportDays ?? DefaultReportDays;
        var localMidnight = completedAt.ToOffset(VietnamOffset).Date.AddDays(1 + days);
        return new DateTimeOffset(localMidnight, VietnamOffset).ToUniversalTime();
    }

    private static Task<ActivityClosingPolicy?> LatestPolicy(ActivityDbContext db, string campusCode, CancellationToken ct) =>
        db.Set<ActivityClosingPolicy>().AsNoTracking().Where(x => x.CampusCode == campusCode)
            .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);

    private static async Task<(ClubActivity Activity, Scope Scope)> Load(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId, ct);
        Require(activity is not null, 404, "ACTIVITY_NOT_FOUND", "Activity does not exist.");
        var scope = await CampusActivityEndpoints.OrganizerScope(activity!, db, http, ct, activity!.Status == ActivityStatuses.Completed);
        Require(scope.Manager || scope.Reviewer, 403, "CLOSING_REPORT_ACCESS_DENIED", "Current club management or review authority is required.");
        return (activity!, scope);
    }

    private static object Response(ActivityClosingReport report, IReadOnlyList<ClosingObjectiveResult>? objectives = null) =>
        new { report.Version, report.Status, report.Summary, report.Improvements, report.SubmittedAtUtc, report.ReviewedAtUtc, report.ReviewNote, objectives };

    private sealed record PolicyInput(int ReportDays, long ExpectedVersion);
    private sealed record ReportInput(string? Summary, string? Improvements, Guid? ExpectedVersion = null, int[]? AchievedObjectiveIndexes = null);
    private sealed record ClosingObjectiveResult(string Text, bool Achieved);
    private sealed record ClosingObjectiveSnapshot(ClosingObjectiveResult[]? Objectives);
    private sealed record ApproveInput(Guid ExpectedVersion, string? Note);
}
