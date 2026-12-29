using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

public sealed record ContestConfigurationInput(Guid ExpectedVersion, bool Enabled, decimal AttendancePoints,
    decimal VerifiedActionPoints, decimal MaxJudgePoints, IReadOnlyList<ContestPrize> Prizes,
    bool? RequiresAttendance = null, string? SubmissionUrl = null);
public sealed record ContestScoreInput(Guid ExpectedVersion, int UserId, string ActionKey, string Kind,
    decimal Score, string Reason, string Evidence, Guid? SubmissionId = null);

public static partial class ActivityContestEndpoints
{
    private static bool CanManage(ActivityResourceEndpoints.ResourceScope scope, HttpContext http) =>
        scope.Manager || http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin);
    private static bool CanSetContestType(ClubActivity activity, DateTimeOffset now) =>
        IsCampusActivity(activity) && activity.Status == ActivityStatuses.Scheduled
        && activity.PublicationStatus == "DRAFT" && activity.StartTimeUtc > now;
    private static bool IsCampusActivity(ClubActivity activity) => activity.ClubId == 0 && activity.OrganizerCampusCode is not null;
    public static void MapActivityContestEndpoints(this IEndpointRouteBuilder app)
    {
        var group = SafeGroup(app, "/api/activities/{activityId:int}/contest").WithTags("Activity contests");
        group.MapGet("", Read);
        group.MapPut("", Configure);
        group.MapPost("/scores", Score);
        group.MapGet("/submissions", ReadSubmissions);
        group.MapPost("/submissions", SubmitEntry);
        group.MapGet("/submissions/{submissionId:guid}/download", DownloadSubmission);
        app.MapGet("/api/internal/contests/{activityId:int}/awards", Proof).ExcludeFromDescription();
    }

    private static async Task<IResult> Read(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        var row = await db.Set<ActivityContest>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
        var canManage = CanManage(scope, http) && scope.Activity.Status != ActivityStatuses.Cancelled;
        var canSetContestType = canManage && CanSetContestType(scope.Activity, Now(http)) && row?.FinalizedAt is null
            && !await db.Set<ActivityHandover>().AnyAsync(x => x.ActivityId == activityId && x.Status == "PENDING", ct);
        if (row is null || !row.Enabled)
            return Results.Ok(new
            {
                activityId,
                enabled = false,
                version = row?.Version ?? Guid.Empty,
                canManage,
                canConfigure = canSetContestType,
                canSetContestType
            });
        var standings = await ActivityContestStandings.Read(db, row, ct);
        var now = Now(http);
        var canSubmitEntry = row.SubmissionUrl is not null
            && scope.Activity.PublicationStatus == "PUBLISHED"
            && scope.Activity.StartTimeUtc <= now && SubmissionOpen(scope.Activity, row, now)
            && standings.Any(entry => entry.UserId == http.User.GetUserId());
        var pending = row.VerifiedActionPoints > 0 ? await db.Set<ActivityActionCompletion>()
            .CountAsync(x => x.ActivityId == activityId && x.Status == "PENDING", ct) : 0;
        var prizes = JsonSerializer.Deserialize<ContestPrize[]>(row.PrizesJson) ?? [];
        var scores = canManage ? await db.Set<ActivityContestScore>().AsNoTracking().Where(x => x.ActivityId == activityId)
            .OrderByDescending(x => x.Id).Take(100).ToArrayAsync(ct) : [];
        return Results.Ok(new
        {
            activityId,
            row.Enabled,
            row.Version,
            row.RequiresAttendance,
            hasSubmissionLink = row.SubmissionUrl is not null,
            canSubmitEntry,
            submissionUrl = canSubmitEntry || canManage ? row.SubmissionUrl : null,
            row.AttendancePoints,
            row.VerifiedActionPoints,
            row.MaxJudgePoints,
            row.FinalizedAt,
            row.AwardedAt,
            canManage,
            canScore = canManage && row.FinalizedAt is null && scope.Activity.EndTimeUtc > Now(http),
            canConfigure = canManage && row.FinalizedAt is null && scope.Activity.StartTimeUtc > Now(http),
            canSetContestType,
            submissionsAvailable = true,
            pendingVerifications = pending,
            prizes,
            standings,
            scoreHistory = scores,
            tieRule = "COMPETITION_RANK_ALL_TIES_AWARDED",
            scoreUnit = "CONTEST_POINTS",
            autoAward = true
        });
    }

    private static async Task<IResult> Configure(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        Require(CanManage(scope, http), 403, "CONTEST_MANAGEMENT_REQUIRED", "Current activity management is required.");
        var input = await Body<ContestConfigurationInput>(http, ct);
        var submissionUrl = input.SubmissionUrl?.Trim();
        Require(string.IsNullOrEmpty(submissionUrl) || submissionUrl.Length <= 1000
            && Uri.TryCreate(submissionUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(uri.UserInfo), 400, "INVALID_CONTEST_SUBMISSION_URL", "Đường dẫn nộp bài phải bắt đầu bằng https://.");
        Require(input.AttendancePoints is >= 0 and <= 10000 && input.VerifiedActionPoints is >= 0 and <= 10000
            && input.MaxJudgePoints is > 0 and <= 100000 && input.Prizes is { Count: <= 20 }
            && new[] { input.AttendancePoints, input.VerifiedActionPoints, input.MaxJudgePoints }.All(x => decimal.Round(x, 4) == x),
            400, "INVALID_CONTEST_RULES", "Provide bounded four-decimal scoring rules and up to 20 prizes.");
        var ordered = input.Prizes.OrderBy(x => x.FromRank).ToArray();
        Require(ordered.All(x => x.FromRank > 0 && x.ToRank >= x.FromRank && x.ToRank <= 100000 && x.RewardId != Guid.Empty)
            && !ordered.Zip(ordered.Skip(1)).Any(x => x.First.ToRank >= x.Second.FromRank),
            400, "INVALID_CONTEST_PRIZES", "Prize rank ranges must be positive, bounded and non-overlapping.");
        if (ordered.Length > 0)
        {
            var catalog = await PrizeCatalog(scope.Activity.ClubId, http.RequestServices, http.RequestServices.GetRequiredService<IConfiguration>(), ct);
            Require(ordered.All(x => catalog.Any(y => y.Id == x.RewardId && y.ClubId == scope.Activity.ClubId)),
                409, "CONTEST_PRIZE_UNAVAILABLE", "Choose published rewards belonging to this activity club.");
            ordered = ordered.Select(x => x with { Label = catalog.Single(y => y.Id == x.RewardId).Label }).ToArray();
        }
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var activity = await db.Activities.SingleAsync(x => x.Id == activityId, ct);
            var row = await db.Set<ActivityContest>().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            Require(activity.Status != ActivityStatuses.Cancelled && activity.EndTimeUtc > Now(http)
                && row?.FinalizedAt is null, 409, "CONTEST_LOCKED", "Ended, cancelled or finalized contests cannot change rules.");
            var canSetType = CanSetContestType(activity, Now(http));
            if (IsCampusActivity(activity))
                Require(!await db.Set<ActivityHandover>().AnyAsync(x => x.ActivityId == activityId && x.Status == "PENDING", ct),
                    409, "HANDOVER_PENDING", "Hãy đợi CLB phản hồi đề nghị bàn giao trước khi chỉnh cuộc thi.");
            Require(canSetType || row is { Enabled: true } && input.Enabled, 409, "CONTEST_TYPE_LOCKED",
                "Chỉ có thể bật hoặc tắt cuộc thi cấp trường khi hoạt động còn là bản nháp và chưa bắt đầu.");
            Require((row?.Version ?? Guid.Empty) == input.ExpectedVersion, 409, "STALE_CONTEST", "Tải lại để lấy cấu hình cuộc thi mới nhất.");
            Require(activity.StartTimeUtc > Now(http), 409, "CONTEST_RULES_LOCKED", "Rules and prizes are locked once the contest starts.");
            Require(canSetType || (input.RequiresAttendance is null && input.SubmissionUrl is null),
                409, "CONTEST_FORMAT_LOCKED", "Hình thức cuộc thi đã được xác định và không thể thay đổi ở bước này.");
            if (row is null)
            {
                row = new ActivityContest { ActivityId = activityId };
                db.Add(row);
            }
            if (canSetType)
            {
                row.Enabled = input.Enabled;
                row.RequiresAttendance = input.RequiresAttendance ?? row.RequiresAttendance ?? false;
                if (input.SubmissionUrl is not null) row.SubmissionUrl = string.IsNullOrEmpty(submissionUrl) ? null : submissionUrl;
            }
            Require(row.RequiresAttendance != false || input.AttendancePoints == 0,
                400, "CONTEST_ATTENDANCE_NOT_REQUIRED", "Cuộc thi này không tính điểm từ điểm danh.");
            row.AttendancePoints = input.AttendancePoints;
            row.VerifiedActionPoints = input.VerifiedActionPoints; row.MaxJudgePoints = input.MaxJudgePoints;
            row.PrizesJson = JsonSerializer.Serialize(ordered); row.Version = Guid.NewGuid();
            row.UpdatedBy = http.User.GetUserId(); row.UpdatedAt = Now(http);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { activityId, row.Version, row.Enabled });
        }, ct);
    }

    private static async Task<IResult> Score(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        Require(CanManage(scope, http), 403, "CONTEST_MANAGEMENT_REQUIRED", "Current activity management is required.");
        var input = await Body<ContestScoreInput>(http, ct);
        var actionKey = input.ActionKey?.Trim();
        Require(input.UserId > 0 && input.UserId != http.User.GetUserId()
            && (input.SubmissionId.HasValue ? input.Kind == "PRODUCT_REVIEW" :
                actionKey is { Length: >= 1 and <= 100 } && !actionKey.StartsWith(SubmissionActionPrefix, StringComparison.OrdinalIgnoreCase)
                && input.Kind is "ROUND_RESULT" or "QUIZ_RESULT" or "PRODUCT_REVIEW" or "PENALTY"
                && input.Evidence?.Trim().Length is >= 3 and <= 1000)
            && input.Reason?.Trim().Length is >= 5 and <= 1000
            && decimal.Round(input.Score, 4) == input.Score,
            400, "INVALID_CONTEST_SCORE", "Use a named action, evidence and reason; judges cannot score themselves.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var row = await db.Set<ActivityContest>().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            var activity = await db.Activities.SingleAsync(x => x.Id == activityId, ct);
            Require(row is { Enabled: true, FinalizedAt: null } && activity.Status != ActivityStatuses.Cancelled
                && (input.SubmissionId.HasValue || activity.EndTimeUtc > Now(http)), 409, "CONTEST_SCORE_LOCKED", "Contest scores are closed.");
            Require(row!.Version == input.ExpectedVersion, 409, "STALE_CONTEST", "Reload the contest before scoring.");
            Require(input.Kind == "PENALTY" ? input.Score >= -row.MaxJudgePoints && input.Score <= 0
                : input.Score >= 0 && input.Score <= row.MaxJudgePoints, 400, "CONTEST_SCORE_OUT_OF_RANGE", "The score exceeds the configured action limit.");
            Require(await db.ActivityParticipants.AnyAsync(x => x.ActivityId == activityId && x.UserId == input.UserId && x.CancelledAtUtc == null, ct),
                409, "CONTEST_PARTICIPANT_REQUIRED", "Only currently registered participants can receive a score.");
            ActivityContestSubmission? submission = null;
            if (input.SubmissionId is { } submissionId)
            {
                submission = await db.Set<ActivityContestSubmission>().SingleOrDefaultAsync(x => x.Id == submissionId
                    && x.ActivityId == activityId && x.UserId == input.UserId, ct);
                Require(submission is not null, 404, "CONTEST_SUBMISSION_NOT_FOUND", "The participant has not submitted this entry.");
                submission!.GradedAtUtc = Now(http);
            }
            db.Add(new ActivityContestScore
            {
                ActivityId = activityId,
                UserId = input.UserId,
                ActionKey = submission is null ? actionKey! : $"{SubmissionActionPrefix}{submission.Id:N}",
                Kind = input.Kind,
                Score = input.Score,
                Reason = input.Reason!.Trim(),
                Evidence = submission is null ? input.Evidence!.Trim() : SubmissionDownloadPath(activityId, submission.Id),
                ActorId = http.User.GetUserId(),
                CreatedAt = Now(http)
            });
            row.Version = Guid.NewGuid(); row.UpdatedAt = Now(http); row.UpdatedBy = http.User.GetUserId();
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { activityId, row.Version, input.UserId, input.Score });
        }, ct);
    }

    private static async Task<IResult> Proof(int activityId, ActivityDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Unauthorized();
        var row = await db.Set<ActivityContest>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
        var activity = await db.Activities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == activityId, ct);
        if (row is not { Enabled: true, FinalizedAt: not null } || activity is null || activity.Status != ActivityStatuses.Completed)
            return Results.NotFound();
        return Results.Ok(new ContestAwardProof(activityId, activity.ClubId, row.Version, row.FinalizedAt.Value,
            (JsonSerializer.Deserialize<ContestStanding[]>(row.ResultsJson) ?? []).Where(x => x.Rank > 0).ToArray(), JsonSerializer.Deserialize<ContestPrize[]>(row.PrizesJson) ?? []));
    }

    internal static async Task<ContestPrizeDefinition[]> PrizeCatalog(int clubId, IServiceProvider services, IConfiguration configuration, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/contests/rewards/{clubId}");
        request.Headers.Add("X-Internal-Workflow-Token", configuration["Security:InternalWorkflowToken"]);
        using var response = await services.GetRequiredService<IHttpClientFactory>().CreateClient("ContestRewards").SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ContestPrizeDefinition[]>(ct) ?? [];
    }
}
