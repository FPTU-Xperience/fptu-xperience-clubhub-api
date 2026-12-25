using System.Text.Json;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Endpoints;

internal static class ActivityActionHelpers
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string ScoringStatus = "DEFERRED_BY_PRODUCT_OWNER";
    internal sealed class WorkflowException(int status, string code, string message) : Exception(message)
    {
        internal int Status { get; } = status;
        internal string Code { get; } = code;
    }
    internal static void Require(bool valid, int status, string code, string message)
    {
        if (!valid) throw new WorkflowException(status, code, message);
    }
    internal static RouteGroupBuilder SafeGroup(IEndpointRouteBuilder app, string path)
    {
        var group = app.MapGroup(path).RequireAuthorization(AuthPolicies.BusinessAccess);
        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (WorkflowException e) { return ApiOperations.Error(e.Status, e.Code, e.Message); }
            catch (JsonException) { return ApiOperations.Error(400, "INVALID_BODY", "Use the documented JSON fields and types."); }
            catch (Exception e) when (IsSqlWriteConflict(e))
            { return ApiOperations.Error(409, "CONCURRENT_UPDATE", "Another operation won the transaction. Reload before retrying."); }
            catch (HttpRequestException) { return ApiOperations.Error(503, "AUTHORITY_UNAVAILABLE", "A required authority could not be verified. Retry later."); }
            catch (TaskCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
            { return ApiOperations.Error(503, "AUTHORITY_UNAVAILABLE", "An authority timed out."); }
        });
        return group;
    }
    private static bool IsSqlWriteConflict(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is Microsoft.Data.SqlClient.SqlException { Number: 1205 or 3960 }) return true;
        return false;
    }
    internal static async Task<T> Body<T>(HttpContext http, CancellationToken ct)
    {
        const int limit = 256 * 1024;
        Require(http.Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) == true,
            415, "JSON_REQUIRED", "Use application/json.");
        Require(http.Request.ContentLength is null or <= limit, 413, "PAYLOAD_TOO_LARGE", "The maximum payload is 256 KiB.");
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await http.Request.Body.ReadAsync(bytes, ct)) > 0)
        {
            Require(buffer.Length + count <= limit, 413, "PAYLOAD_TOO_LARGE", "The maximum payload is 256 KiB.");
            buffer.Write(bytes, 0, count);
        }
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 20 });
        UniqueFields(document.RootElement);
        if (typeof(T) == typeof(ActivityPublicationInput))
            Require(document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(x => x.Name.Equals("isPublished", StringComparison.OrdinalIgnoreCase)),
                400, "PUBLICATION_FLAG_REQUIRED", "Provide isPublished explicitly.");
        return document.RootElement.Deserialize<T>(Json) ?? throw new JsonException();
    }
    private static void UniqueFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in value.EnumerateObject())
            {
                Require(names.Add(field.Name), 400, "DUPLICATE_FIELD", "Duplicate JSON fields are not accepted.");
                UniqueFields(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) UniqueFields(item);
    }
    internal static DateTimeOffset Now(HttpContext http) =>
        http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;

    internal sealed record Scope(InternalUserProfile Account, ClubExperienceAuthority Club, bool Manager, bool Reviewer, ClubAccessSnapshot? Access = null)
    {
        internal bool Can(string permission) => Manager || Access?.HasCapability(permission) == true;
    }
    internal static async Task<Scope> Authorize(int clubId, HttpContext http, CancellationToken ct, bool allowInactiveReviewer = false)
    {
        var actor = http.User.GetUserId();
        var account = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actor], ct)).GetValueOrDefault(actor);
        Require(account is { IsActive: true, IsLocked: false }, 403, "ACCOUNT_UNAVAILABLE", "An active account is required.");
        var club = await http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>().GetAsync(clubId, actor, ct);
        var reviewer = http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin);
        Require(club is not null && (club.IsActive || allowInactiveReviewer && reviewer), 404, "CLUB_UNAVAILABLE", "The club is unavailable.");
        Require(http.User.IsInRole(AuthRoles.Admin) || account!.CampusCode == club!.CampusCode,
            403, "CAMPUS_SCOPE_DENIED", "This club belongs to another campus.");
        var scopes = await http.RequestServices.GetRequiredService<ClubAccessClient>()
            .GetMyAccessAsync(http.GetBearerToken(), ct, true);
        var manager = scopes.Any(x => x.ClubId == clubId && x.CanManage) || allowInactiveReviewer && reviewer && !club!.IsActive;
        return new(account!, club!, manager,
            reviewer, scopes.SingleOrDefault(x => x.ClubId == clubId));
    }
    internal static void Manager(Scope scope, string? permission = null) => Require(scope.Manager || permission is not null && scope.Can(permission), 403, "MANAGEMENT_REQUIRED", "Current scoped club authority is required.");
    internal static bool Mutable(ClubActivity activity, HttpContext http) =>
        activity.Status == ActivityStatuses.Scheduled && activity.EndTimeUtc > Now(http);
    internal static void Expected(int expected, int actual) =>
        Require(expected > 0 && expected == actual && actual < int.MaxValue, 409, "STALE_VERSION", "Reload the current version before retrying.");

    internal static ActivityApplicationInput Normalize(ActivityApplicationInput value) => value with
    {
        Period = value.Period?.Trim(),
        Title = value.Title?.Trim() ?? "",
        Description = value.Description?.Trim() ?? "",
        Objective = value.Objective?.Trim() ?? "",
        ContestSubmissionUrl = string.IsNullOrWhiteSpace(value.ContestSubmissionUrl) ? null : value.ContestSubmissionUrl.Trim(),
        Location = value is { IsContest: true, ContestRequiresAttendance: false } ? "Trực tuyến" : string.IsNullOrWhiteSpace(value.Location) && value.MapPoint is { } point
            ? FormattableString.Invariant($"Tọa độ · {point.Latitude:F6}, {point.Longitude:F6}")
            : value.Location?.Trim() ?? "",
        ExpectedVersion = null,
        RawBudget = value.FixedActionXp ? null : value.RawBudget,
        PolicyVersion = value.FixedActionXp ? null : value.PolicyVersion,
        FundingAttributes = value.FixedActionXp ? null : value.FundingAttributes,
        Actions = value.Actions?.Select(x => x is null ? throw new JsonException() : x with { Name = x.Name?.Trim() ?? "" }).ToArray() ?? [],
        Staffing = value.Staffing?.Select(x => x is null ? throw new JsonException() : x with { DisplayName = null }).ToArray()
    };
    internal static void Validate(ActivityApplicationInput value, bool submit, HttpContext http)
    {
        Require(value.ContestRequiresAttendance is null || value.IsContest == true,
            400, "INVALID_CONTEST_ATTENDANCE", "Chỉ chọn yêu cầu điểm danh cho cuộc thi.");
        Require(value.ContestSubmissionUrl is null || (value.IsContest == true
            && value.ContestSubmissionUrl.Length <= 1000
            && Uri.TryCreate(value.ContestSubmissionUrl, UriKind.Absolute, out var submission)
            && submission.Scheme == Uri.UriSchemeHttps && submission.Host.Length > 0 && submission.UserInfo.Length == 0
            && submission.IsWellFormedOriginalString()),
            400, "INVALID_CONTEST_SUBMISSION_URL", "Nhập liên kết nộp bài HTTPS hợp lệ, tối đa 1.000 ký tự.");
        var onlineContest = value is { IsContest: true, ContestRequiresAttendance: false };
        if (onlineContest)
            Require(value.MapPoint is null && value.VenueIds is not { Length: > 0 }
                && value.Actions?.All(action => action.VerificationMethod != "ATTENDANCE") == true,
                400, "CONTEST_ATTENDANCE_NOT_REQUIRED", "Cuộc thi không yêu cầu điểm danh dùng bài nộp trực tuyến và không đặt phòng.");
        Require(!value.WithoutXp || value.FixedActionXp && !value.RawBudget.HasValue && !value.PolicyVersion.HasValue && value.FundingAttributes is null,
            400, "INVALID_UNSCORED_PLAN", "Use the activity plan without an XP reservation.");
        Require(value.MapPoint is null || (value.VenueIds is not { Length: > 0 }
            && double.IsFinite(value.MapPoint.Latitude) && double.IsFinite(value.MapPoint.Longitude)
            && value.MapPoint.Latitude is >= -90 and <= 90 && value.MapPoint.Longitude is >= -180 and <= 180),
            400, "INVALID_MAP_POINT", "Ghim một điểm hợp lệ trên bản đồ hoặc chọn phòng campus.");
        if (value.FixedActionXp)
        {
            Require((value.Title?.Length ?? 0) <= 120, 400, "INVALID_APPLICATION_TITLE", "Tên hoạt động tối đa 120 ký tự.");
            Require(value.Objectives is { Count: <= 20 },
                400, "INVALID_APPLICATION_OBJECTIVES", "Nhập tối đa 20 mục tiêu.");
            if (value.ObjectiveDetails is { } details)
            {
                Require(details.Count == value.Objectives!.Count
                    && details.All(x => x is { Title.Length: <= 120, Description.Length: <= 2000 })
                    && details.Select(x => string.Join(" · ", new[] { x.Title.Trim(), x.Description.Trim() }
                        .Where(text => text.Length > 0))).SequenceEqual(value.Objectives),
                    400, "INVALID_APPLICATION_OBJECTIVES", "Tiêu đề mục tiêu tối đa 120 ký tự và nội dung tối đa 2.000 ký tự.");
            }
            else
            {
                Require(value.Objectives!.All(x => x is not null && x.Length <= 2000),
                    400, "INVALID_APPLICATION_OBJECTIVES", "Mỗi mục tiêu tối đa 2.000 ký tự.");
            }
            if (submit)
                Require(value.Objectives!.Count > 0 && value.Objectives.All(x => !string.IsNullOrWhiteSpace(x)),
                    400, "APPLICATION_OBJECTIVES_REQUIRED", "Nhập ít nhất một mục tiêu trước khi gửi duyệt.");
        }
        if (value.RawBudget.HasValue || value.PolicyVersion.HasValue || value.FundingAttributes is not null)
            Require(value.RawBudget is > 0 and <= 1_000_000_000 && decimal.Round(value.RawBudget.Value, 4) == value.RawBudget
                && value.PolicyVersion is { } fundingPolicy && fundingPolicy != Guid.Empty
                && VerifiedExperienceRules.Validate(value.FundingAttributes) is null
                && value.FundingAttributes!.Role == ContributionRoles.Participant && value.FundingAttributes.Result == BonusResults.None
                && value.FundingAttributes.Scale == value.Scale && value.FundingAttributes.PillarWeights.All(x => RadarPillars.CoreSix.Contains(x.Pillar)),
                400, "INVALID_RAW_FUNDING_PLAN", "Provide a positive raw budget, approved policy and valid six-axis funding attributes.");
        Require(value.ClubId > 0 && !string.IsNullOrWhiteSpace(value.Period) && value.Period.Length <= 40
            && value.Title?.Length <= 200 && value.Description?.Length <= 2000 && value.Objective?.Length <= 2000
            && value.Location?.Length <= 200 && ActivityScales.All.Contains(value.Scale)
            && value.Actions is { Count: <= 100 }, 400, "INVALID_APPLICATION", "Check content lengths, semester, scale and action count.");
        if (value.FixedActionXp && !submit) return;
        Require(!value.StartTimeUtc.HasValue || !value.EndTimeUtc.HasValue || value.EndTimeUtc > value.StartTimeUtc,
            400, "INVALID_SCHEDULE", "The activity must end after it starts.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in value.Actions!)
        {
            var allowsZeroXp = value.FixedActionXp && action.VerificationMethod == "ATTENDANCE";
            Require(!string.IsNullOrWhiteSpace(action.ClientId) && action.ClientId.Length <= 80 && ids.Add(action.ClientId)
                && action.Name?.Length <= 200 && (value.WithoutXp
                    ? action.BasePoints == 0
                    : action.BasePoints is >= 0 and <= 100000 && (allowsZeroXp || action.BasePoints > 0))
                && decimal.Round(action.BasePoints, 4) == action.BasePoints
                && ContributionRoles.All.Contains(action.ContributionRole)
                && action.ScaleSource is "ACTIVITY" or "OVERRIDE"
                && (action.ScaleSource == "ACTIVITY" ? action.Scale is null : ActivityScales.All.Contains(action.Scale))
                && action.ExpectedPeople is >= 1 and <= 100000 && action.ExpectedOccurrencesPerPerson is >= 1 and <= 1000
                && action.MaxAwardsPerPerson is >= 1 and <= 1000 && action.MaxAwardCount is >= 1 and <= 1000000
                && action.VerificationMethod is "ATTENDANCE" or "WORK_REVIEW"
                && action.CompletionMode == "FULL_ONLY" && action.StackingRule == "ADDITIVE",
                400, "INVALID_ACTION", "Check action IDs, action type, XP and participant counts. An attendance action may use 0 XP.");
        }
        if (value.FixedActionXp && submit)
        {
            var participants = value.Actions.Where(action => onlineContest
                ? action.ContributionRole == "Participant" && action.VerificationMethod == "WORK_REVIEW"
                : action.VerificationMethod == "ATTENDANCE").ToArray();
            var hosts = value.Actions.Where(action => action.ContributionRole == "Leader").ToArray();
            var staff = value.Actions.Where(action => action.ContributionRole == "Organizer").ToArray();
            Require(participants.Length == 1 && participants[0].ContributionRole == "Participant" && hosts.Length == 1
                && hosts[0].VerificationMethod == "WORK_REVIEW" && staff.Length == (value.IncludeStaff ? 1 : 0)
                && staff.All(action => action.VerificationMethod == "WORK_REVIEW"),
                400, "INVALID_FIXED_ACTION_PLAN", onlineContest
                    ? "Cần phần việc nộp bài, Host và Staff nếu đã bật Staff."
                    : "Cần phần việc điểm danh, Host và Staff nếu đã bật Staff.");
            var attendees = participants[0].ExpectedPeople;
            foreach (var action in hosts.Concat(staff))
            {
                var suggested = Math.Max(1, (int)Math.Ceiling(attendees / (action.ContributionRole == "Leader" ? 200m : 100m)));
                var minimum = (suggested + 1) / 2;
                var maximum = suggested * 3 / 2;
                Require(action.ExpectedPeople >= minimum && action.ExpectedPeople <= maximum,
                    400, "INVALID_ACTION_STAFFING_COUNT", $"{action.Name}: chọn từ {minimum} đến {maximum} người.");
            }
        }
        if (value.Recruitment is { } recruitment)
        {
            Require(recruitment.Visibility is "PUBLIC" or "PRIVATE" && recruitment.Eligibility is "SCHOOL_STUDENTS" or "CLUB_MEMBERS"
                && (recruitment.Visibility != "PRIVATE" || recruitment.Eligibility == "CLUB_MEMBERS")
                && recruitment.Positions is { Count: > 0 and <= 100 }, 400, "INVALID_RECRUITMENT", "Check recruitment scope and positions.");
            var positions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var position in recruitment.Positions!)
            {
                Require(position is not null && ids.Contains(position.ActionClientId) && positions.Add(position.ActionClientId)
                    && position.Capacity > 0 && position.Capacity <= value.Actions.Single(x => x.ClientId == position.ActionClientId).ExpectedPeople,
                    400, "INVALID_POSITION", "Positions must reference distinct actions within planned capacity.");
                if (value.FixedActionXp)
                    Require(value.Actions.Single(x => x.ClientId == position!.ActionClientId).VerificationMethod != "ATTENDANCE",
                        400, "INVALID_POSITION", "Tuyển bổ sung chỉ áp dụng cho phần việc Host hoặc Staff.");
            }
        }
        if (submit)
        {
            Require(value.StartTimeUtc.HasValue && value.EndTimeUtc.HasValue, 400, "INCOMPLETE_APPLICATION",
                "Provide the planned start and end times before submission or approval.");
            Require(value.StartTimeUtc > Now(http), 400, "APPLICATION_SCHEDULE_EXPIRED",
                "The planned start time has passed. Request a revision so the club can update its schedule before approval.");
            Require(!string.IsNullOrWhiteSpace(value.Title) && !string.IsNullOrWhiteSpace(value.Description)
                && (value.FixedActionXp || !string.IsNullOrWhiteSpace(value.Objective)) && !string.IsNullOrWhiteSpace(value.Location)
                && value.IndependentActionsConfirmed && value.Actions.Count > 0
                && value.Actions.All(x => !string.IsNullOrWhiteSpace(x.Name))
                && value.EndTimeUtc > value.StartTimeUtc,
                400, "INCOMPLETE_APPLICATION", "Complete the dossier, independent actions and future schedule before submission.");
        }
    }
    internal static async Task<SemesterReference> Semester(ActivityApplicationInput input, HttpContext http, CancellationToken ct, bool checkSchedule = true)
    {
        var semester = await http.RequestServices.GetRequiredService<SemesterCatalogClient>().ResolveAsync(input.Period!, http, ct);
        Require(semester is { IsActive: true, StartDate: not null, EndDate: not null }, 409, "SEMESTER_UNAVAILABLE", "Use an active authoritative semester with dates.");
        Require(!checkSchedule || (!input.StartTimeUtc.HasValue || input.StartTimeUtc >= semester!.StartDate)
            && (!input.EndTimeUtc.HasValue || input.EndTimeUtc < semester!.EndDate!.Value.AddDays(1)),
            400, "OUTSIDE_SEMESTER", "The activity must fit the authoritative semester bounds.");
        return semester!;
    }
    internal static void History(ActivityDbContext db, ActivityApplication value, HttpContext http, string? reason = null) =>
        db.Add(new ActivityApplicationHistory
        {
            ApplicationId = value.Id,
            Version = value.Version,
            Revision = value.Revision,
            Status = value.Status,
            ContentJson = value.ContentJson,
            ActorId = http.User.GetUserId(),
            Reason = reason,
            CreatedAt = Now(http)
        });
    internal static void Audit(ActivityDbContext db, ActivityExecution value, HttpContext http, string action, object snapshot) =>
        db.Add(new ActivityExecutionAudit
        {
            ActivityId = value.ActivityId,
            Version = value.Version,
            ActorId = http.User.GetUserId(),
            Action = action,
            SnapshotJson = JsonSerializer.Serialize(snapshot, Json),
            CreatedAt = Now(http)
        });
    internal static async Task<object> ApplicationResponse(ActivityDbContext db, ActivityApplication row, Scope scope, HttpContext http, CancellationToken ct)
    {
        var content = JsonSerializer.Deserialize<ActivityApplicationInput>(row.ContentJson, Json)!;
        var activityId = await db.Set<ActivityExecution>().Where(x => x.ApplicationId == row.Id).Select(x => (int?)x.ActivityId).SingleOrDefaultAsync(ct);
        var booking = await ActivityBookingEndpoints.ForApplication(db, row, Now(http), ct);
        var reviewReason = await db.Set<ActivityApplicationHistory>().AsNoTracking()
            .Where(x => x.ApplicationId == row.Id && (x.Status == "REVISION_REQUESTED" || x.Status == "REJECTED"))
            .OrderByDescending(x => x.Version).Select(x => x.Reason).FirstOrDefaultAsync(ct);
        return new
        {
            row.Id,
            row.Version,
            row.Revision,
            row.Status,
            reviewReason,
            row.ClubId,
            content.Period,
            content.Title,
            content.ActivityType,
            content.IsContest,
            content.ContestRequiresAttendance,
            content.ContestSubmissionUrl,
            activityTypeLabel = content.ActivityType is { } type ? RadarPillars.GetVietnameseName(type) : null,
            content.Description,
            content.Objective,
            content.Objectives,
            content.ObjectiveDetails,
            content.FixedActionXp,
            content.WithoutXp,
            content.IncludeStaff,
            content.Location,
            content.MapPoint,
            venueIds = content.VenueIds ?? [],
            content.VenueLocation,
            content.StartTimeUtc,
            content.EndTimeUtc,
            content.Scale,
            content.IsInternal,
            content.TagSelection,
            content.IndependentActionsConfirmed,
            content.Actions,
            content.Recruitment,
            content.Staffing,
            activityId,
            booking,
            content.RawBudget,
            content.PolicyVersion,
            content.FundingAttributes,
            expectedRawXp = content.RawBudget,
            scoringStatus = content.RawBudget.HasValue ? "RAW_FUNDING_REQUIRED" : ScoringStatus,
            canAwardPoints = false,
            capabilities = new { canEdit = scope.Can("event.registrations.manage") && row.Status is "DRAFT" or "REVISION_REQUESTED", canSubmit = scope.Can("event.registrations.manage") && row.Status is "DRAFT" or "REVISION_REQUESTED", canReview = scope.Reviewer && row.CreatedBy != scope.Account.Id && row.Status == "SUBMITTED" },
            row.CreatedAt,
            row.UpdatedAt
        };
    }
}
