using System.Data;
using System.Text.Json.Serialization;
using AdminService.Data;
using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using static AdminService.Services.RawFundingLedger;

namespace AdminService.Endpoints;

public static class RawFundingEndpoints
{
    public static void MapRawFundingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/raw-funding").RequireAuthorization(AdminPolicies.AnyActor).WithTags("Raw-point funding");
        group.MapGet("/{clubId:int}", Read);
        group.MapGet("/reservations/{id:guid}", Detail).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPost("/{clubId:int}/grants", Grant).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPost("/reservations/{id:guid}/reconcile", ReconcileSource).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPost("/reservations/{id:guid}/settle", FinalizeSettlement).RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapPost("/reservations/{id:guid}/increase-budget", IncreaseBudget).RequireAuthorization(AdminPolicies.BackofficeUser);
        app.MapPost("/api/internal/experience/raw-funding/reserve", ReserveSource)
            .RequireAuthorization(AdminPolicies.BackofficeUser).ExcludeFromDescription();
    }

    private sealed record Scope(string Campus, InternalUserProfile Actor, bool Reviewer, bool OrganizationActive);

    private static bool CampusPreparation(int clubId, string campus, Semester semester, HttpContext http)
    {
        var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var configuredCampus = configuration["SemesterTransition:Campus"] ?? CampusCodes.HoChiMinh;
        return clubId == 0 && campus == configuredCampus && !semester.IsActive &&
            semester.StartDate is { } starts && now >= starts.AddDays(-SemesterTransition.PreparationDays) && now < starts;
    }

    private static async Task<Scope> Access(int clubId, string? campus, HttpContext http, CancellationToken ct)
    {
        var actorId = http.User.GetUserId();
        var actor = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actorId], ct)).GetValueOrDefault(actorId);
        Require(actor is { IsActive: true, IsLocked: false }, "ACCOUNT_UNAVAILABLE", "An active account is required.", 403);
        var staff = http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin);
        var active = true;
        if (clubId > 0)
        {
            var club = await http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>().GetAsync(clubId, actorId, ct);
            Require(club is not null && (staff || club.IsActive), "CLUB_UNAVAILABLE", "The club must exist; inactive history is restricted to campus staff.", 404);
            active = club.IsActive;
            campus = club!.CampusCode;
            if (!staff)
            {
                var scopes = await http.RequestServices.GetRequiredService<ClubAccessClient>().GetMyAccessAsync(http.GetBearerToken(), ct, true);
                Require(scopes.Any(x => x.ClubId == clubId && (x.HasCapability("club.finance.read")
                    || (x.IsTreasurer && x.IsApprovedMember && x.Capabilities is null))),
                    "RAW_FUNDING_ACCESS_DENIED", "Current club finance authority is required.", 403);
            }
        }
        else Require(clubId == 0 && staff, "RAW_FUNDING_ACCESS_DENIED", "Campus raw pools require current staff authority.", 403);
        campus ??= actor!.CampusCode;
        Require(CampusCodes.FiveCampuses.Contains(campus) && (http.User.IsInRole(AuthRoles.Admin) || campus == actor!.CampusCode),
            "CAMPUS_SCOPE_DENIED", "Raw funding belongs to the actor's current campus.", 403);
        return new(campus, actor!, staff, active);
    }

    private static async Task<Semester> Semester(AdminDbContext db, string identifier, CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(identifier) && identifier.Length <= 40, "SEMESTER_REQUIRED", "Choose a configured semester.", 400);
        var guid = Guid.TryParse(identifier, out var parsed) ? parsed : Guid.Empty;
        var code = identifier.Trim().ToUpperInvariant();
        var row = await db.Semesters.AsNoTracking().SingleOrDefaultAsync(x => x.Id == guid || x.SemesterCode == code, ct);
        Require(row is not null, "SEMESTER_NOT_FOUND", "Choose a configured semester.", 404); return row!;
    }

    private static async Task<IResult> Read(int clubId, string semesterId, string? campus, int? page, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await Access(clubId, campus, http, ct); var semester = await Semester(db, semesterId, ct);
        var canReadLedger = clubId == 0;
        var account = await db.Set<RawFundingAccount>().AsNoTracking().SingleOrDefaultAsync(x => x.ClubId == 0 && x.CampusCode == scope.Campus && x.SemesterId == semester.SemesterCode, ct);
        if (account is not null) await Reconcile(db, account, ct);
        var current = page ?? 1; Require(current is >= 1 and <= 100000, "INVALID_PAGINATION", "Use page 1–100000.", 400);
        var query = db.Set<RawFundingEntry>().AsNoTracking().Where(x => canReadLedger && x.ClubId == clubId && x.CampusCode == scope.Campus && x.SemesterId == semester.SemesterCode);
        var total = await query.CountAsync(ct);
        var entries = await query.OrderByDescending(x => x.RecordedAt).ThenBy(x => x.Id).Skip((current - 1) * 20).Take(20).ToListAsync(ct);
        var reservationQuery = db.Set<RawFundingReservation>().AsNoTracking().Where(x => canReadLedger && x.ClubId == clubId && x.CampusCode == scope.Campus && x.SemesterId == semester.SemesterCode);
        var reservationTotal = await reservationQuery.CountAsync(ct);
        var reservations = await reservationQuery
            .OrderByDescending(x => x.ReservedAt).Skip((current - 1) * 20).Take(20).ToListAsync(ct);
        return Results.Ok(new
        {
            clubId, scope.Campus, semesterId = semester.SemesterCode, version = canReadLedger ? account?.Version ?? Guid.Empty : Guid.Empty,
            poolScope = "CAMPUS_SHARED",
            granted = account?.Granted ?? 0, available = account?.Available ?? 0, reserved = account?.Reserved ?? 0, spent = account?.Spent ?? 0,
            entries = entries.Select(x => new { x.Id, x.Kind, x.GrantedDelta, x.AvailableDelta, x.ReservedDelta, x.SpentDelta, x.ReservationId, x.ContributionId, x.ExperienceEffectId, x.ActorId, x.RecordedAt, x.Reason }),
            reservations = reservations.Select(x => new { x.Id, x.SourceKey, x.SourceVersion, x.ActivityId, x.PolicyVersion, x.Budget, x.Spent, x.Status, x.Version, x.ReservedAt }),
            page = current, pageSize = 20, total, reservationTotal, capabilities = new { canGrant = canReadLedger && scope.Reviewer && scope.OrganizationActive &&
                (semester.IsActive || CampusPreparation(clubId, scope.Campus, semester, http)), canReconcile = canReadLedger && scope.Reviewer, canSettle = canReadLedger && scope.Reviewer },
            basis = "IMMUTABLE_RAW_LEDGER", unit = "RAW_POINTS"
        });
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record GrantInput(string SemesterId, string? Campus, Guid ExpectedVersion, decimal Amount, string Reason);
    private static async Task<IResult> Grant(int clubId, GrantInput input, AdminDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await Access(clubId, input.Campus, http, ct);
        Require(scope.Reviewer, "RAW_GRANT_DENIED", "Only campus staff may grant raw points.", 403);
        Require(clubId == 0, "CAMPUS_RAW_POOL_REQUIRED",
            "Cấp điểm vào quỹ chung của cơ sở. CTSV phân bổ điểm khi duyệt từng hoạt động.");
        Require(input.Amount is > 0 and <= 1_000_000_000 && decimal.Round(input.Amount, 4) == input.Amount && input.Reason?.Trim().Length is >= 5 and <= 1000,
            "INVALID_RAW_GRANT", "Provide a positive four-decimal raw grant and a reason of 5–1000 characters.", 400);
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var current = await Access(clubId, input.Campus, http, ct); var semester = await Semester(db, input.SemesterId, ct);
            var preparing = CampusPreparation(clubId, current.Campus, semester, http);
            Require(current.Reviewer && current.OrganizationActive && (semester.IsActive || preparing), "RAW_GRANT_DENIED",
                "Cấp quỹ trong kỳ đang hoạt động hoặc chuẩn bị quỹ tổng trong giai đoạn chuyển kỳ.", 403);
            var account = await db.Set<RawFundingAccount>().SingleOrDefaultAsync(x => x.ClubId == clubId && x.CampusCode == current.Campus && x.SemesterId == semester.SemesterCode, ct);
            Require(input.ExpectedVersion == (account?.Version ?? Guid.Empty), "STALE_RAW_ACCOUNT", "Reload the current raw funding balance.");
            var kind = preparing && account is null ? "POOL_TRANSFER_IN" : "GRANT";
            if (account is null) { account = new RawFundingAccount { ClubId = clubId, CampusCode = current.Campus, SemesterId = semester.SemesterCode }; db.Add(account); }
            else await Reconcile(db, account, ct);
            Append(db, account, $"grant:{Guid.NewGuid():N}", kind, input.Amount, input.Amount, 0, 0, current.Actor.Id, input.Reason.Trim());
            return Results.Ok(new { account.Version, account.Granted, account.Available, account.Reserved, account.Spent });
        }, ct);
    }

    private static async Task<IResult> ReserveSource(ReserveRawFundingRequest input, AdminDbContext db, RawFundingActivityClient sources, IConfiguration configuration, HttpContext http, CancellationToken ct)
    {
        Require(VerifiedExperienceRules.InternalRequest(http, configuration), "INTERNAL_AUTHORITY_REQUIRED", "Internal source authority is required.", 403);
        Require(input.SourceKey is { Length: <= 160 } && System.Text.RegularExpressions.Regex.IsMatch(input.SourceKey, "^(APPLICATION|CAMPUS):[1-9][0-9]*$")
            && input.ExpectedSourceVersion is { Length: > 0 and <= 100 }, "INVALID_RAW_SOURCE", "Use a versioned opening source.", 400);
        var proof = await sources.Read(input.SourceKey, ct);
        Require(proof is { Status: "SUBMITTED", Budget: > 0, PolicyVersion: not null } && proof.Version == input.ExpectedSourceVersion && proof.SourceKey == input.SourceKey,
            "RAW_SOURCE_CHANGED", "Reserve only the current submitted opening revision.");
        var scope = await Access(proof!.ClubId, proof.CampusCode, http, ct);
        Require(scope.Reviewer && scope.OrganizationActive && (proof.SourceKey.StartsWith("CAMPUS:", StringComparison.Ordinal) || proof.CreatedBy != scope.Actor.Id)
            && scope.Campus == proof.CampusCode, "INDEPENDENT_REVIEW_REQUIRED", "An independent campus reviewer must approve a club funding source.", 403);
        var prior = await db.Set<RawFundingReservation>().AsNoTracking().SingleOrDefaultAsync(x => x.SourceKey == proof.SourceKey && x.SourceVersion == proof.Version, ct);
        Require(prior is null || prior.Status == "RESERVED", "RAW_SOURCE_REVISION_REQUIRED", "A refunded or settled opening revision cannot reuse its former reservation receipt. Submit a new source revision.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var policy = await VerifiedExperienceService.PolicyAsync(db, proof.PolicyVersion!.Value, proof.SemesterId, configuration["Experience:Environment"] ?? "PROJECT", ct);
            Require(policy is { Scope: "PERIOD" }, "RAW_POLICY_REQUIRED", "Use the approved period policy for this exact semester and environment.");
            var row = await Reserve(db, 0, proof.CampusCode, proof.SemesterId, proof.SourceKey, proof.Version, proof.PolicyVersion.Value, proof.Budget!.Value, scope.Actor.Id, ct);
            return Results.Ok(new RawFundingReceipt(row.Id, row.ClubId, row.CampusCode, row.SemesterId, row.SourceKey, row.SourceVersion, row.PolicyVersion, row.Budget, row.Status));
        }, ct);
    }

    private sealed record CandidateDecision(Guid Id, Guid ExpectedVersion, string Decision, string? Role);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record BudgetIncreaseInput(Guid ExpectedVersion, Guid ExpectedAccountVersion, decimal Amount, string Reason);
    private static async Task<IResult> IncreaseBudget(Guid id, BudgetIncreaseInput input, AdminDbContext db, RawFundingActivityClient sources, HttpContext http, CancellationToken ct)
    {
        Require(input.Amount is > 0 and <= 1_000_000_000 && decimal.Round(input.Amount, 4) == input.Amount
            && input.Reason?.Trim().Length is >= 5 and <= 1000, "INVALID_BUDGET_INCREASE", "Use positive four-decimal raw points and a reason of 5–1000 characters.", 400);
        var row = await db.Set<RawFundingReservation>().SingleOrDefaultAsync(x => x.Id == id, ct);
        Require(row is not null, "RAW_RESERVATION_NOT_FOUND", "The raw reservation does not exist.", 404);
        var scope = await Access(row.ClubId, row.CampusCode, http, ct);
        Require(scope.Reviewer && scope.OrganizationActive, "RAW_REVIEW_DENIED", "Current campus review authority and an active organization are required.", 403);
        var proof = await sources.Read(row.SourceKey, ct);
        Require(proof is { ActivityId: not null } && proof.FundingReservationId == id && proof.Status is "APPROVED" or "SCHEDULED" or "COMPLETED" or "POSTPONED",
            "RAW_SOURCE_CHANGED", "Increase only a confirmed funded activity that has not been cancelled.");
        Require(proof.CreatedBy != scope.Actor.Id, "INDEPENDENT_REVIEW_REQUIRED", "A different campus reviewer must approve a budget increase.", 403);
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await db.Entry(row).ReloadAsync(ct);
            var current = await Access(proof.ClubId, row.CampusCode, http, ct);
            Require(current.Reviewer && current.OrganizationActive && current.Campus == row.CampusCode && proof.CreatedBy != current.Actor.Id, "INDEPENDENT_REVIEW_REQUIRED", "Current independent review authority and an active organization are required.", 403);
            Require(row.Status == "RESERVED" && row.Version == input.ExpectedVersion && row.Budget + input.Amount <= 1_000_000_000,
                "STALE_RAW_RESERVATION", "Reload the open raw reservation before changing its budget.");
            var account = await Account(db, row.ClubId, row.CampusCode, row.SemesterId, ct);
            Require(account.Version == input.ExpectedAccountVersion, "STALE_RAW_ACCOUNT", "Reload the current pool balance.");
            Append(db, account, $"budget-increase:{Guid.NewGuid():N}", "BUDGET_INCREASE", 0, -input.Amount, input.Amount, 0,
                current.Actor.Id, input.Reason.Trim(), row);
            row.Budget += input.Amount; row.Version = Guid.NewGuid();
            return Results.Ok(new { row.Id, row.Version, row.Budget, accountVersion = account.Version });
        }, ct);
    }
    private sealed record DecisionInput(Guid ExpectedVersion, string Reason, IReadOnlyList<CandidateDecision>? Decisions = null,
        string? ShortfallResolution = null, Guid? ExpectedAccountVersion = null);

    private static async Task<IResult> Detail(Guid id, AdminDbContext db, RawFundingActivityClient sources, HttpContext http, CancellationToken ct)
    {
        var row = await db.Set<RawFundingReservation>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        Require(row is not null, "RAW_RESERVATION_NOT_FOUND", "The raw reservation does not exist.", 404);
        var scope = await Access(row!.ClubId, row.CampusCode, http, ct); Require(scope.Reviewer, "RAW_REVIEW_DENIED", "Campus review authority is required.", 403);
        var proof = await sources.Read(row.SourceKey, ct);
        var activityId = proof?.FundingReservationId == id ? proof.ActivityId : null;
        var rows = activityId is null ? [] : await db.Contributions.AsNoTracking().Where(x => x.ActivityId == activityId).OrderBy(x => x.UserId).ToListAsync(ct);
        var profiles = new Dictionary<int, InternalUserProfile>();
        foreach (var batch in rows.Select(x => x.UserId).Distinct().Chunk(100))
            foreach (var profile in await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync(batch, ct)) profiles[profile.Key] = profile.Value;
        var eligibleKeys = proof?.Candidates.Select(candidate => (candidate.UserId, candidate.SourceKey)).ToHashSet() ?? [];
        var receivedKeys = rows.Select(candidate => (candidate.UserId, candidate.SourceKey)).ToHashSet();
        var missing = eligibleKeys.Count(key => !receivedKeys.Contains(key));
        return Results.Ok(new
        {
            row.Id, row.Version, row.Status, row.Budget, row.Spent, row.PolicyVersion, row.SourceKey, row.CampusCode,
            activityId, closingApproved = proof?.ClosingApproved == true, pendingCandidateMessages = missing,
            autoSettlementPending = proof is not null && AutomaticDecisions(row, proof, rows) is not null,
            canSettle = row.Status == "RESERVED" && proof?.ClosingApproved == true && missing == 0 && rows.All(x => x.UserId != scope.Actor.Id),
            candidates = rows.Select(x =>
            {
                var source = VerifiedExperienceService.Read<ExperienceSourceSnapshot>(x.SourceSnapshotJson);
                return new { x.Id, x.UserId, x.SourceKey, x.SourceType, x.Status, x.Version, x.RawPoints,
                actionName = x.SourceType == "CLOSING_ACTION" ? source.Title : null,
                studentName = profiles.GetValueOrDefault(x.UserId)?.DisplayName, studentEmail = profiles.GetValueOrDefault(x.UserId)?.Email,
                evidenceRefs = VerifiedExperienceService.Read<List<Guid>>(x.EvidenceRefsJson),
                proposedAttributes = VerifiedExperienceService.Read<ContributionAttributes>(x.ProposedAttributesJson),
                sourceAttributes = source.Attributes,
                awardOptions = (x.SourceType == "CLOSING_DUTY" ? ContributionRoles.All : new[] { ContributionRoles.Participant })
                    .Select(role => new { role, rawPoints = source.FixedRawPoints ?? ExperienceScoringCalculator.CalculateRawPoints(source.Attributes.Tier, role, source.Attributes.Scale, BonusResults.None) }).ToArray(),
                eligible = eligibleKeys.Contains((x.UserId, x.SourceKey)) };
            }).ToArray()
        });
    }

    private static CandidateDecision[]? AutomaticDecisions(RawFundingReservation reservation, RawFundingSource proof,
        IReadOnlyList<VerifiedContribution> rows)
    {
        if (reservation.Status != "RESERVED" || reservation.ClubId != 0 || reservation.Spent != 0
            || proof.ClosingReviewedBy is not (> 0) || !proof.ClosingApproved || proof.ActivityId is null
            || proof.FundingReservationId != reservation.Id || proof.CampusCode != reservation.CampusCode
            || proof.SemesterId != reservation.SemesterId)
            return null;

        var eligible = proof.Candidates.Select(candidate => (candidate.UserId, candidate.SourceKey)).ToHashSet();
        if (rows.Count != eligible.Count) return null;
        var decisions = new List<CandidateDecision>(rows.Count);
        decimal total = 0;
        foreach (var row in rows)
        {
            if (!eligible.Remove((row.UserId, row.SourceKey)) || row.UserId == proof.ClosingReviewedBy
                || row.Status != "SUBMITTED" || row.RawPoints != 0 || SourceReservation(row) != reservation.Id)
                return null;
            var role = (row.SourceType, row.SourceId) switch
            {
                ("CLUB", _) or ("CLOSING_ACTION", "ACTION") => ContributionRoles.Participant,
                ("CLOSING_DUTY", "HOST") => ContributionRoles.Organizer,
                ("CLOSING_DUTY", "STAFF") => ContributionRoles.Contributor,
                _ => null
            };
            if (role is null) return null;
            var source = VerifiedExperienceService.Read<ExperienceSourceSnapshot>(row.SourceSnapshotJson);
            var attributes = source.Attributes with { Role = role, Result = BonusResults.None };
            var fixedPoints = row.SourceType == "CLOSING_ACTION" ? source.FixedRawPoints : null;
            if (source.Policy.PolicyVersion != reservation.PolicyVersion || row.SemesterId != reservation.SemesterId
                || source.ActivityId != proof.ActivityId || VerifiedExperienceRules.Validate(attributes) is not null
                || row.SourceType == "CLOSING_ACTION" && fixedPoints is not (> 0 and <= 100000))
                return null;
            total += fixedPoints ?? ExperienceScoringCalculator.CalculateRawPoints(attributes.Tier, role, attributes.Scale, attributes.Result);
            if (total > reservation.Budget) return null;
            decisions.Add(new(row.Id, row.Version, "APPROVE", role));
        }
        return decisions.ToArray();
    }

    internal static Task SettleVerified(Guid id, RawFundingSource proof, AdminDbContext db,
        IConfiguration configuration, CancellationToken ct) => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var reservation = await db.Set<RawFundingReservation>().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (reservation is null || reservation.Status != "RESERVED" || proof.ActivityId is null || !proof.ClosingReviewedBy.HasValue)
            return;
        var rows = await db.Contributions.Where(x => x.ActivityId == proof.ActivityId).ToListAsync(ct);
        var decisions = AutomaticDecisions(reservation, proof, rows);
        if (decisions is null) return;
        var reviewer = proof.ClosingReviewedBy.Value;
        const string reason = "Tự động ghi XP theo kết quả đã xác minh khi CTSV duyệt báo cáo.";
        await ApproveBatch(reservation, proof, new(reservation.Version, reason, decisions), rows, db, configuration, reviewer, ct);
        reservation.ActivityId ??= proof.ActivityId;
        await Settle(db, reservation, reviewer, reason, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    });

    private static async Task ApproveBatch(RawFundingReservation reservation, RawFundingSource proof, DecisionInput input,
        IReadOnlyList<VerifiedContribution> rows, AdminDbContext db, IConfiguration configuration, int actor, CancellationToken ct)
    {
        Require(rows.All(x => x.UserId != actor), "SELF_REVIEW_FORBIDDEN", "An independent reviewer must decide the whole funded settlement.", 403);
        var eligibleKeys = proof.Candidates.Select(candidate => (candidate.UserId, candidate.SourceKey)).ToHashSet();
        Require(eligibleKeys.IsSubsetOf(rows.Select(row => (row.UserId, row.SourceKey))),
            "XP_CANDIDATE_MESSAGES_PENDING", "Wait for all generated candidates before deciding the complete settlement.");
        var pending = rows.Where(x => x.Status is "SUBMITTED" or "REVISION_REQUESTED").ToArray();
        var decisions = input.Decisions ?? [];
        Require(decisions.Count == pending.Length && decisions.All(x => x is not null) && decisions.Select(x => x.Id).Distinct().Count() == decisions.Count,
            "COMPLETE_SETTLEMENT_REQUIRED", "Decide every pending candidate exactly once in the same settlement.", 400);
        var decisionById = decisions.ToDictionary(decision => decision.Id);
        var policy = await VerifiedExperienceService.PolicyAsync(db, reservation.PolicyVersion, reservation.SemesterId, configuration["Experience:Environment"] ?? "PROJECT", ct);
        Require(policy is not null, "RAW_POLICY_REQUIRED", "The immutable source policy must remain available.");
        var plan = new List<(VerifiedContribution Row, CandidateDecision Decision, ContributionAttributes Attributes, decimal ProposedPoints, decimal? FixedRawPoints)>();
        decimal total = 0;
        foreach (var row in pending)
        {
            var decision = decisionById.GetValueOrDefault(row.Id);
            Require(decision is not null && decision.ExpectedVersion == row.Version, "STALE_SETTLEMENT_CANDIDATE", "Reload the candidate versions before settling.");
            Require(row.UserId != actor, "SELF_REVIEW_FORBIDDEN", "An independent reviewer must decide the full settlement.", 403);
            Require(decision!.Decision is "APPROVE" or "REJECT", "INVALID_SETTLEMENT_DECISION", "Choose approval or rejection for each candidate.", 400);
            Require(SourceReservation(row) == reservation.Id, "RAW_SOURCE_MISMATCH", "Every funded candidate must belong to this raw reservation.");
            var source = VerifiedExperienceService.Read<ExperienceSourceSnapshot>(row.SourceSnapshotJson);
            Require(source.ActivityId == proof.ActivityId && source.Policy.PolicyVersion == reservation.PolicyVersion && row.SemesterId == reservation.SemesterId && row.RawPoints == 0,
                "RAW_SOURCE_MISMATCH", "The candidate source and policy must match the opening reservation.");
            var attributes = source.Attributes with
            {
                Role = decision.Decision == "APPROVE" && row.SourceType == "CLOSING_DUTY" ? decision.Role ?? "" : ContributionRoles.Participant,
                Result = BonusResults.None
            };
            var eligible = eligibleKeys.Contains((row.UserId, row.SourceKey));
            Require(decision.Decision != "APPROVE" || eligible && row.Status == "SUBMITTED" && VerifiedExperienceRules.Validate(attributes) is null,
                "UNVERIFIED_CANDIDATE", "Only a confirmed submitted closing candidate with valid attributes can receive XP.");
            var fixedPoints = row.SourceType == "CLOSING_ACTION" ? source.FixedRawPoints : null;
            Require(row.SourceType != "CLOSING_ACTION" || fixedPoints is > 0 and <= 100000,
                "RAW_SOURCE_MISMATCH", "The approved action XP is missing or invalid.");
            var proposed = decision.Decision == "APPROVE"
                ? fixedPoints ?? ExperienceScoringCalculator.CalculateRawPoints(attributes.Tier, attributes.Role, attributes.Scale, attributes.Result)
                : 0;
            total += proposed;
            plan.Add((row, decision, attributes, proposed, fixedPoints));
        }
        var remaining = reservation.Budget - reservation.Spent;
        var shortfall = total - remaining;
        var prorate = shortfall > 0 && input.ShortfallResolution == "PRORATE";
        if (shortfall > 0 && !prorate)
        {
            Require(input.ShortfallResolution == "TOP_UP", "RAW_BUDGET_EXCEEDED",
                "Chọn bù điểm hoặc chia lại theo quỹ đã duyệt trước khi quyết toán.");
            Require(proof.CreatedBy != actor && reservation.Budget + shortfall <= 1_000_000_000,
                "RAW_TOP_UP_DENIED", "Không thể bổ sung phân bổ cho hồ sơ này.", 403);
            var account = await Account(db, reservation.ClubId, reservation.CampusCode, reservation.SemesterId, ct);
            Require(account.Version == input.ExpectedAccountVersion, "STALE_RAW_ACCOUNT", "Tải lại số dư quỹ trước khi bù điểm.");
            Require(account.Available >= shortfall, "RAW_TOP_UP_UNAVAILABLE", "Quỹ khả dụng không đủ để bù toàn bộ phần chênh lệch.");
            Append(db, account, $"settlement-increase:{reservation.Id:N}:{reservation.Version:N}", "BUDGET_INCREASE",
                0, -shortfall, shortfall, 0, actor, input.Reason.Trim(), reservation);
            reservation.Budget += shortfall;
            await db.SaveChangesAsync(ct);
        }
        foreach (var item in plan)
        {
            var before = item.Row.CurrentRevisionId; var approve = item.Decision.Decision == "APPROVE";
            item.Row.Status = approve ? "APPROVED" : "REJECTED";
            var revision = VerifiedExperienceService.Revision(db, item.Row, approve ? "APPROVED" : "REJECTED", item.Attributes, actor, input.Reason.Trim());
            var decision = new ContributionDecision { ContributionId = item.Row.Id, TargetRevisionId = before, RevisionId = revision.Id,
                ReviewerUserId = actor, Decision = item.Decision.Decision, Reason = input.Reason.Trim(), CreatedAtUtc = DateTimeOffset.UtcNow };
            db.ContributionDecisions.Add(decision);
            if (approve)
            {
                var awarded = prorate ? decimal.Floor(item.ProposedPoints * remaining / total) : item.FixedRawPoints;
                await VerifiedExperienceService.AppendEffectAsync(db, item.Row, revision, null, item.Attributes, policy!, "AWARD", decision.Id, actor,
                    prorate ? "FUNDED_CLOSING_PRORATED" : "FUNDED_CLOSING_SETTLEMENT",
                    input.Reason.Trim(), null, ct, fixedRawPoints: awarded);
            }
            VerifiedExperienceService.Notify(db, item.Row, "REVIEW_RESULT", "Kết quả nghiệm thu điểm trải nghiệm hoạt động");
        }
    }
    private static async Task<IResult> ReconcileSource(Guid id, DecisionInput input, AdminDbContext db, RawFundingActivityClient sources, HttpContext http, CancellationToken ct) =>
        await Decide(id, input, false, db, sources, http, ct);
    private static async Task<IResult> FinalizeSettlement(Guid id, DecisionInput input, AdminDbContext db, RawFundingActivityClient sources, HttpContext http, CancellationToken ct) =>
        await Decide(id, input, true, db, sources, http, ct);
    private static async Task<IResult> Decide(Guid id, DecisionInput input, bool settle, AdminDbContext db, RawFundingActivityClient sources, HttpContext http, CancellationToken ct)
    {
        var row = await db.Set<RawFundingReservation>().SingleOrDefaultAsync(x => x.Id == id, ct);
        Require(row is not null, "RAW_RESERVATION_NOT_FOUND", "The raw reservation does not exist.", 404);
        var scope = await Access(row!.ClubId, row.CampusCode, http, ct); Require(scope.Reviewer, "RAW_REVIEW_DENIED", "Campus review authority is required.", 403);
        Require(input.Reason?.Trim().Length is >= 5 and <= 1000, "REASON_REQUIRED", "Provide a reason of 5–1000 characters.", 400);
        // A dependency failure is never treated as a missing/abandoned source.
        var proof = await sources.Read(row.SourceKey, ct);
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await db.Entry(row).ReloadAsync(ct);
            Require(row.Version == input.ExpectedVersion, "STALE_RAW_RESERVATION", "Reload the raw reservation.");
            var current = await Access(proof?.ClubId ?? row.ClubId, row.CampusCode, http, ct);
            Require(current.Reviewer && current.Campus == row.CampusCode, "RAW_REVIEW_DENIED", "Current review authority is required.", 403);
            if (settle)
            {
                Require(proof is { ClosingApproved: true, ActivityId: not null } && proof.FundingReservationId == id,
                    "CLOSING_SETTLEMENT_NOT_READY", "The funded source needs an approved closing report.");
                Require(row.Status == "RESERVED", "RAW_SETTLEMENT_CLOSED", "Only a reserved activity can be settled.");
                Require(input.ShortfallResolution is null or "TOP_UP" or "PRORATE", "INVALID_SHORTFALL_RESOLUTION",
                    "Chọn bù điểm hoặc chia lại theo quỹ đã duyệt.", 400);
                Require(input.ShortfallResolution != "TOP_UP" || current.OrganizationActive, "RAW_TOP_UP_DENIED",
                    "Chỉ bổ sung quỹ cho đơn vị đang hoạt động.", 403);
                var activityId = proof!.ActivityId!.Value;
                var rows = await db.Contributions.Where(x => x.ActivityId == activityId).ToListAsync(ct);
                await ApproveBatch(row, proof, input, rows, db, http.RequestServices.GetRequiredService<IConfiguration>(), current.Actor.Id, ct);
                row.ActivityId ??= activityId; await Settle(db, row, current.Actor.Id, input.Reason.Trim(), ct);
            }
            else if (proof?.FundingReservationId == id && proof.ActivityId.HasValue)
            { row.ActivityId = proof.ActivityId; row.Version = Guid.NewGuid(); await Reconcile(db, await Account(db, row.ClubId, row.CampusCode, row.SemesterId, ct), ct); }
            else
            {
                Require(!current.OrganizationActive || proof is null || proof.Status != "SUBMITTED" || proof.Version != row.SourceVersion,
                    "RAW_APPROVAL_PENDING", "The matching opening revision is still awaiting a decision; retain its reservation.");
                await Refund(db, row, current.Actor.Id, input.Reason.Trim(), ct);
            }
            return Results.Ok(new { row.Id, row.Status, row.ActivityId, row.Budget, row.Spent, row.Version });
        }, ct);
    }
}
