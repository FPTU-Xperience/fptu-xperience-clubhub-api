using System.Security.Claims;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Messaging;
using ClubService.Contracts;
using ClubService.Data;
using ClubService.Extensions;
using ClubService.Infrastructure;
using ClubService.Mappers;
using ClubService.Models;
using ClubService.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ClubService.Endpoints;

public static class MemberManagementEndpoints
{
    public static void MapMemberManagementEndpoints(this WebApplication app)
    {
        var clubs = app.MapGroup("/api/clubs")
            .WithTags("Member Management")
            .RequireAuthorization(AuthPolicies.BusinessAccess).AddEndpointFilter<ClubReportHub.Shared.Rosters.RosterExceptionFilter>();

        // GET /api/clubs/{clubId}/members - List members with pagination
        clubs.MapGet("/{clubId:int}/members", ListClubMembers)
            .WithName("ListClubMembers")
            .WithDescription("List all members of a club with pagination and filtering");

        clubs.MapPost("/{clubId:int}/members", InviteClubMember)
            .AddEndpointFilter<ClubReportHub.Shared.Rosters.RosterExceptionFilter>()
            .WithName("InviteClubMember")
            .WithDescription("Create a pending invitation; the member must accept the club rules through /join before approval");

        // GET /api/clubs/{clubId}/members/{memberId} - Get member details
        clubs.MapGet("/{clubId:int}/members/{memberId:int}", GetMemberDetails)
            .WithName("GetMemberDetails")
            .WithDescription("Get detailed information about a specific member");

        clubs.MapPut("/{clubId:int}/members/{memberId:int}", UpdateMemberProfile)
            .WithName("UpdateClubMemberProfile")
            .WithDescription("Update member contact/profile fields; role, identity, consent and membership status cannot be changed here");

        // DELETE /api/clubs/{clubId}/members/{memberId} - Remove member from club
        clubs.MapDelete("/{clubId:int}/members/{memberId:int}", RemoveMember)
            .WithName("RemoveMember")
            .WithDescription("Remove a member from the club");

        // GET /api/clubs/{clubId}/member-roster - Get member roster
        clubs.MapGet("/{clubId:int}/member-roster", GetMemberRoster)
            .WithName("GetMemberRoster")
            .WithDescription("Get member roster for a club");

        // POST /api/clubs/{clubId}/member-roster/resolve - Resolve roster members
        clubs.MapPost("/{clubId:int}/member-roster/resolve", ResolveRosterMembers)
            .WithName("ResolveRosterMembers")
            .WithDescription("Resolve specific members from the roster");
    }

    private static async Task<IResult> InviteClubMember(
        int clubId,
        ClaimsPrincipal user,
        ClubDbContext db,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var request = await BoundedJsonRequest.ReadAsync<JsonElement>(http, 16 * 1024, cancellationToken);
        if (request.ValueKind != JsonValueKind.Object ||
            !request.TryGetProperty("userId", out var userIdValue) ||
            !request.TryGetProperty("fullName", out var fullNameValue) ||
            fullNameValue.ValueKind != JsonValueKind.String ||
            !request.TryGetProperty("role", out var roleValue) ||
            roleValue.ValueKind != JsonValueKind.String)
        {
            return Results.BadRequest(new { message = "userId, fullName and role are required." });
        }

        var parsedNumber = 0;
        var validUserId = (userIdValue.ValueKind == JsonValueKind.Number &&
                userIdValue.TryGetInt32(out parsedNumber) && parsedNumber > 0) ||
            (userIdValue.ValueKind == JsonValueKind.String &&
                int.TryParse(userIdValue.GetString(), out parsedNumber) && parsedNumber > 0);
        var fullName = fullNameValue.GetString()?.Trim();
        if (!validUserId || string.IsNullOrWhiteSpace(fullName) || fullName.Length > 200 ||
            roleValue.GetString() != AuthRoles.ClubMember)
        {
            return Results.BadRequest(new { message = "Invitation requires a positive userId, a valid name and CLUB_MEMBER role." });
        }
        if (!request.TryGetProperty("semesterId", out var semesterValue) || semesterValue.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(semesterValue.GetString()) || semesterValue.GetString()!.Length > 40)
            return ApiOperations.Error(400, "SEMESTER_REQUIRED", "Select the canonical invitation semester.");
        if (request.EnumerateObject().Any(x => x.Name is not ("userId" or "fullName" or "role" or "semesterId" or "expectedRosterVersion")))
            return ApiOperations.Error(400, "UNKNOWN_INVITATION_FIELD", "Use only the documented invitation fields.");
        Guid? expectedRoster = null;
        if (request.TryGetProperty("expectedRosterVersion", out var rosterValue))
        {
            if (rosterValue.ValueKind != JsonValueKind.String || !Guid.TryParse(rosterValue.GetString(), out var parsed))
                return ApiOperations.Error(400, "INVALID_ROSTER_VERSION", "Use the roster GUID version returned by the search.");
            expectedRoster = parsed;
        }

        var club = await db.Clubs.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == clubId && x.IsActive, cancellationToken);
        if (club is null) return Results.NotFound();
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, http, "club.members.recruit"))
            return Results.Forbid();
        if (!user.IsSuperAdmin() && club.CampusCode != CampusCodes.Global && user.GetCampus() != club.CampusCode)
            return Results.Forbid();

        var profiles = http.RequestServices.GetService<CurrentUserProfileClient>();
        if (profiles is null) return ApiOperations.Error(503, "PROFILE_SERVICE_UNAVAILABLE", "The canonical account client is unconfigured.");
        InternalUserProfile? target;
        try { target = (await profiles.GetAsync([parsedNumber], cancellationToken)).GetValueOrDefault(parsedNumber); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        { return ApiOperations.Error(503, "PROFILE_SERVICE_UNAVAILABLE", "The canonical account service is unavailable."); }
        if (target is null) return Results.NotFound();
        if (!target.IsActive || target.IsLocked || club.CampusCode != CampusCodes.Global && target.CampusCode != club.CampusCode)
            return ApiOperations.Error(422, "STUDENT_NOT_ELIGIBLE", "The target account is inactive, locked or outside the club campus.");
        fullName = target.DisplayName.Trim();
        if (string.IsNullOrEmpty(fullName) || fullName.Length > 200)
            return ApiOperations.Error(503, "PROFILE_SERVICE_UNAVAILABLE", "The canonical account name is invalid.");
        var rosterCampus = club.CampusCode == CampusCodes.Global ? target.CampusCode : club.CampusCode;
        if (club.CampusCode == CampusCodes.Global && !user.IsSuperAdmin() && rosterCampus != user.GetCampus()) return Results.Forbid();
        var eligibility = await ClubRosterEligibility.Check(club, parsedNumber, semesterValue.GetString(), rosterCampus, http, cancellationToken);
        if (eligibility.Error is not null) return eligibility.Error;
        return await ApiOperations.ExecuteAsync(http, db, request, async () =>
        {
            if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, http, "club.members.recruit")) return ApiOperations.Error(403, "RECRUITMENT_AUTHORITY_REQUIRED", "Current club recruitment authority is required.");
            if (await db.ClubManagerAssignments.AnyAsync(x => x.ClubId == clubId && x.ManagerUserId == parsedNumber && x.IsActive, cancellationToken)
                || await db.ClubMemberships.IgnoreQueryFilters().AnyAsync(x => x.ClubId == clubId && x.UserId == parsedNumber && !x.IsDeleted, cancellationToken))
                return ApiOperations.Error(409, "MEMBERSHIP_EXISTS", "A current membership, invitation or manager assignment already exists.");
            var latest = await ClubRosterEligibility.Check(club, parsedNumber, semesterValue.GetString(), rosterCampus, http, cancellationToken);
            if (latest.Error is not null) return latest.Error;
            if (expectedRoster.HasValue && expectedRoster != latest.Roster!.Version)
                return ApiOperations.Error(409, "ROSTER_CHANGED", "The roster changed after the search. Select the student again.");
            var membership = new ClubMembership
            {
                ClubId = clubId,
                UserId = parsedNumber,
                FullName = fullName,
                Role = ClubMemberRoles.Member,
                Status = ClubMembershipStatuses.Pending,
                AcceptedClubRules = false,
                CommittedToParticipate = false,
                Source = ClubMembershipSources.Invitation,
                InvitedByUserId = user.GetUserId(),
                InvitedAtUtc = DateTimeOffset.UtcNow
            };
            ClubRosterEligibility.Apply(membership, latest.Roster);
            membership.InvitedRosterRevisionId = latest.Roster!.RevisionId;
            membership.InvitedRosterVersion = latest.Roster.Version;
            db.ClubMemberships.Add(membership);
            await db.SaveChangesAsync(cancellationToken);
            db.MembershipActions.Add(new ClubMembershipAction
            {
                MembershipId = membership.Id,
                ActorUserId = user.GetUserId(),
                Action = "INVITED",
                PreviousStatus = "",
                Status = membership.Status,
                PreviousVersion = Guid.Empty,
                Version = membership.ConcurrencyToken,
                OccurredAtUtc = DateTimeOffset.UtcNow
            });
            db.AddOutboxMessage(new ExperienceNotificationEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, clubId,
                [membership.UserId], "CLUB_INVITATION", "Bạn nhận được lời mời tham gia CLB", "/v2/my-clubs"), ExperienceRoutingKeys.Notification);
            return Results.Created($"/api/clubs/memberships/{membership.Id}", new
            {
                membership.Id,
                membership.ClubId,
                membership.UserId,
                membership.FullName,
                role = AuthRoles.ClubMember,
                membership.Status,
                membership.RequestedAtUtc,
                membership.Source,
                invitedAt = membership.InvitedAtUtc,
                membership.SemesterId,
                membership.RosterRevisionId,
                membership.RosterVersion,
                membership.InvitedRosterRevisionId,
                version = membership.ConcurrencyToken
            });
        }, cancellationToken, required: false);
    }

    private static async Task<IResult> ListClubMembers(
        int clubId,
        string? search,
        string? status,
        string? role,
        string? sortBy,
        string? sortDirection,
        int? page,
        int? pageSize,
        ClubDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext))
            return Results.Forbid();

        var club = await db.Clubs.AsNoTracking().Where(x => x.Id == clubId)
            .Select(x => new { x.CampusCode }).FirstOrDefaultAsync(cancellationToken);
        if (club is null)
            return Results.NotFound(new { message = "Club not found." });

        if (user.IsInRole(AuthRoles.StudentAffairsAdmin) && !user.IsInRole(AuthRoles.Admin))
        {
            var campus = CampusCodes.Normalize(user.FindFirstValue("campus"), "");
            if (!CampusCodes.FiveCampuses.Contains(campus) || club.CampusCode != campus)
                return Results.Forbid();
        }

        var actualPage = Math.Max(1, page ?? 1);
        var actualPageSize = Math.Clamp(pageSize ?? 10, 1, 100);

        var query = ClubMemberQuery.ApplyFilters(
            db.ClubMemberships.AsNoTracking().Where(x => x.ClubId == clubId),
            search, status, role);
        query = ClubMemberQuery.ApplySort(query, sortBy, sortDirection);

        var totalItems = await query.CountAsync(cancellationToken);
        var memberships = await query.Skip((actualPage - 1) * actualPageSize).Take(actualPageSize).ToListAsync(cancellationToken);

        var memberUserIds = memberships.Select(x => x.UserId).ToArray();
        var activeManagerUserIds = await db.ClubManagerAssignments.AsNoTracking()
            .Where(x => x.ClubId == clubId && x.IsActive && memberUserIds.Contains(x.ManagerUserId))
            .Select(x => x.ManagerUserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var statisticsClient = httpContext.RequestServices.GetService<ActivityStatisticsClient>();
        var statisticsAvailable = statisticsClient is not null;
        IReadOnlyDictionary<int, ActivityMemberStatistics> statistics;
        try
        {
            statistics = statisticsClient is not null
                ? await statisticsClient.GetBatchAsync(
                    clubId,
                    memberships.Select(x => new ActivityMemberInput(x.UserId, x.ReviewedAtUtc ?? x.RequestedAtUtc)).ToArray(),
                    httpContext.GetBearerToken(),
                    cancellationToken)
                : new Dictionary<int, ActivityMemberStatistics>();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            var logger = httpContext.RequestServices.GetService<ILogger<ActivityStatisticsClient>>();
            logger?.LogWarning(exception, "Activity statistics are temporarily unavailable for club {ClubId}.", clubId);
            statisticsAvailable = false;
            statistics = new Dictionary<int, ActivityMemberStatistics>();
        }

        IReadOnlyDictionary<int, InternalUserProfile> profiles = new Dictionary<int, InternalUserProfile>();
        var profileClient = httpContext.RequestServices.GetService<CurrentUserProfileClient>();
        if (profileClient is not null)
            try { profiles = await profileClient.GetAsync(memberships.Select(x => x.UserId), cancellationToken); }
            catch (HttpRequestException) { return ApiOperations.Error(503, "PROFILE_SERVICE_UNAVAILABLE", "Current member profiles are unavailable."); }
        var items = memberships.Select(x =>
        {
            var item = statistics.GetValueOrDefault(x.UserId, new ActivityMemberStatistics(x.UserId, 0, 0, 0));
            profiles.TryGetValue(x.UserId, out var profile);
            return new ClubMemberListItemResponse(
                x.Id, x.ClubId, x.UserId, profile?.DisplayName ?? x.FullName, profile?.Email ?? x.Email, profile is null ? x.PhoneNumber : profile.PhoneNumber ?? "",
                ClubMemberRoleRules.ResolveDisplayRole(x.Role, activeManagerUserIds.Contains(x.UserId)),
                x.Status,
                x.ReviewedAtUtc ?? x.RequestedAtUtc,
                new MemberParticipationResponse(statisticsAvailable ? item.EligibleActivities : null, statisticsAvailable ? item.AttendedActivities : null,
                    statisticsAvailable ? item.ParticipationRate : null)
                { Available = statisticsAvailable })
            { ProfileSource = profile is null ? "application-snapshot" : "user-profile" };
        }).ToArray();

        return Results.Ok(new PagedClubMembersResponse(
            items, actualPage, actualPageSize, totalItems,
            totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)actualPageSize)));
    }

    private static async Task<IResult> GetMemberDetails(
        int clubId,
        int memberId,
        int? historyPage,
        int? historyPageSize,
        ClubDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext))
            return Results.Forbid();

        var membership = await db.ClubMemberships.AsNoTracking()
            .Include(x => x.Club)
            .FirstOrDefaultAsync(x => x.Id == memberId && x.ClubId == clubId, cancellationToken);

        if (membership is null)
            return Results.NotFound(new { message = "Member not found in this club." });

        var actualHistoryPage = Math.Max(1, historyPage ?? 1);
        var actualHistoryPageSize = Math.Clamp(historyPageSize ?? 10, 1, 100);

        var statisticsClient = httpContext.RequestServices.GetService<ActivityStatisticsClient>();
        var statisticsAvailable = statisticsClient is not null;
        ActivityStatisticsDetail detail;
        try
        {
            detail = statisticsClient is not null
                ? await statisticsClient.GetDetailAsync(
                    clubId,
                    new ActivityStatisticsDetailQuery(
                        membership.UserId,
                        membership.ReviewedAtUtc ?? membership.RequestedAtUtc,
                        actualHistoryPage,
                        actualHistoryPageSize),
                    httpContext.GetBearerToken(),
                    cancellationToken)
                : new ActivityStatisticsDetail(new ActivityMemberStatistics(membership.UserId, 0, 0, 0), Array.Empty<ActivityHistoryItem>(), actualHistoryPage, actualHistoryPageSize, 0, 0);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            var logger = httpContext.RequestServices.GetService<ILogger<ActivityStatisticsClient>>();
            logger?.LogWarning(exception, "Activity statistics detail is temporarily unavailable for member {MemberId} in club {ClubId}.", memberId, clubId);
            statisticsAvailable = false;
            detail = new ActivityStatisticsDetail(new ActivityMemberStatistics(membership.UserId, 0, 0, 0), Array.Empty<ActivityHistoryItem>(), actualHistoryPage, actualHistoryPageSize, 0, 0);
        }

        InternalUserProfile? currentProfile = null;
        var profilesClient = httpContext.RequestServices.GetService<CurrentUserProfileClient>();
        if (profilesClient is not null)
            try { currentProfile = (await profilesClient.GetAsync([membership.UserId], cancellationToken)).GetValueOrDefault(membership.UserId); }
            catch (HttpRequestException) { return ApiOperations.Error(503, "PROFILE_SERVICE_UNAVAILABLE", "Current member profile is unavailable."); }
        var applicationSnapshot = ClubMappers.ToMembershipResponse(membership);
        var currentMember = currentProfile is null ? applicationSnapshot : applicationSnapshot with
        { FullName = currentProfile.DisplayName, Email = currentProfile.Email, PhoneNumber = currentProfile.PhoneNumber ?? "", DateOfBirth = null, Address = "" };
        return Results.Ok(new ClubMemberDetailResponse(
            currentMember,
            membership.ReviewedAtUtc ?? membership.RequestedAtUtc,
            new MemberParticipationResponse(
                statisticsAvailable ? detail.Statistics.EligibleActivities : null,
                statisticsAvailable ? detail.Statistics.AttendedActivities : null,
                statisticsAvailable ? detail.Statistics.ParticipationRate : null)
            { Available = statisticsAvailable },
            detail.Items.Select(x => new MemberActivityHistoryItemResponse(
                x.ActivityId, x.Title, x.StartTimeUtc, x.ActivityStatus, x.AttendanceStatus)).ToArray(),
            actualHistoryPage,
            actualHistoryPageSize,
            detail.TotalItems,
            detail.TotalPages)
        {
            ApplicationSnapshot = applicationSnapshot,
            CurrentProfile = currentProfile?.Profile,
            ProfileSource = currentProfile is null ? "application-snapshot" : "user-profile"
        });
    }

    private static async Task<IResult> UpdateMemberProfile(
        int clubId,
        int memberId,
        UpdateClubMemberProfileRequest request,
        ClubDbContext db,
        ClaimsPrincipal user,
        ILogger<Program> logger,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken))
            return Results.Forbid();

        var membership = await db.ClubMemberships.Include(x => x.Club)
            .FirstOrDefaultAsync(x => x.Id == memberId && x.ClubId == clubId, cancellationToken);
        if (membership is null)
            return Results.NotFound(new { message = "Member not found in this club." });

        var fullName = request.FullName?.Trim();
        var email = request.Email?.Trim();
        var phone = request.PhoneNumber?.Trim();
        var address = request.Address?.Trim();
        var gender = request.Gender?.Trim();
        if (fullName is null && email is null && phone is null && address is null && gender is null && request.DateOfBirth is null)
            return Results.BadRequest(new { message = "Provide at least one profile field to update." });

        if (fullName is { Length: 0 or > 200 }
            || email is { Length: 0 or > 255 }
            || (email is not null && !new EmailAddressAttribute().IsValid(email))
            || phone is { Length: 0 or > 40 }
            || address is { Length: > 500 }
            || gender is { Length: > 20 }
            || (request.DateOfBirth.HasValue && (request.DateOfBirth.Value == DateOnly.MinValue
                || request.DateOfBirth.Value > DateOnly.FromDateTime(DateTime.UtcNow))))
        {
            return Results.BadRequest(new { message = "Invalid profile field: check name, email, phone, date of birth and field lengths." });
        }

        return Results.Json(new
        {
            code = "PERSONAL_PROFILE_SELF_ONLY",
            message = "Personal information is updated by its owner through /api/users/me. The membership application remains a historical snapshot."
        },
            statusCode: StatusCodes.Status403Forbidden);
    }

    internal static async Task<IResult> RemoveMember(
        int clubId,
        int memberId,
        Guid? expectedVersion,
        ClubDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ILogger<Program> logger,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext))
            return Results.Forbid();

        var membership = await db.ClubMemberships.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == memberId && x.ClubId == clubId, cancellationToken);

        if (membership is null)
            return Results.NotFound(new { message = "Member not found in this club." });

        return await ApiOperations.ExecuteAsync(httpContext, db, new { clubId, memberId, expectedVersion }, async () =>
        {
            if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext)) return ApiOperations.Error(403, "MEMBERSHIP_AUTHORITY_REQUIRED", "Current scoped leadership is required.");
            if (membership.IsDeleted) return Results.NotFound();
            if (expectedVersion.HasValue && expectedVersion != membership.ConcurrencyToken)
                return ApiOperations.Error(409, "STALE_VERSION", "Reload the member before removal.");
            var isActiveManager = await db.ClubManagerAssignments.AsNoTracking()
                .AnyAsync(x => x.ClubId == clubId && x.ManagerUserId == membership.UserId && x.IsActive, cancellationToken);

            var removalError = ClubMemberRoleRules.ValidateRemoval(isActiveManager);
            if (removalError is not null)
                return Results.Conflict(new { message = removalError });
            if (await db.Set<ClubViceAppointment>().AnyAsync(x => x.ClubId == clubId && x.UserId == membership.UserId && x.Status == "APPROVED" && x.Until > DateTimeOffset.UtcNow, cancellationToken))
                return ApiOperations.Error(409, "LEADERSHIP_REVOCATION_REQUIRED", "CTSV must revoke the protected vice appointment before forced membership removal.");
            var previousStatus = membership.Status;

            membership.IsDeleted = true;
            membership.DeletedAtUtc = DateTimeOffset.UtcNow;
            membership.DeletedByUserId = user.GetUserId();
            membership.Status = ClubMembershipStatuses.Inactive;
            membership.TreasurerSlot = null;
            var club = await db.Clubs.SingleAsync(x => x.Id == clubId, cancellationToken);
            club.ConcurrencyToken = Guid.NewGuid();
            var removalAudit = ClubGovernanceAudit.Record(db, clubId, "MEMBERSHIP", "MEMBER_DEPARTED", "",
                new { membershipId = membership.Id, membership.UserId, displayName = membership.FullName, before = previousStatus, after = membership.Status }, httpContext, membership.Id, membership.UserId);
            var configuration = await ClubGovernancePolicy.Current(db, clubId, httpContext, cancellationToken);
            if (configuration is not null && configuration.Groups.Any(g => g.Assignments.Any(a => a.MembershipId == membership.Id)))
            {
                var next = configuration with { Groups = configuration.Groups.Select(g => g with { Assignments = g.Assignments.Where(a => a.MembershipId != membership.Id).ToArray() }).ToArray() };
                var term = await db.Set<ClubGovernanceTerm>().SingleAsync(x => x.ClubId == clubId && x.SemesterId == configuration.SemesterId, cancellationToken);
                var revision = await ClubGovernanceEndpoints.Append(term, configuration, next, "MEMBER_DEPARTED", "", db, httpContext, cancellationToken);
                removalAudit.RevisionId = revision.Id;
            }

            db.AddOutboxMessage(new ClubAccessInvalidatedEvent(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                clubId,
                [membership.UserId]), EventRoutingKeys.ClubAccessInvalidated);

            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Membership {MembershipId} was soft-deleted from club {ClubId} by user {UserId}",
                memberId, clubId, user.GetUserId());

            return Results.NoContent();
        }, cancellationToken, required: false);
    }

    private static async Task<IResult> GetMemberRoster(
        int clubId,
        DateTimeOffset joinedOnOrBefore,
        string? search,
        int page,
        int pageSize,
        ClubDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext))
            return Results.Forbid();

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.ClubMemberships.AsNoTracking()
            .Where(x => x.ClubId == clubId
                && x.Status == ClubMembershipStatuses.Approved
                && (x.ReviewedAtUtc ?? x.RequestedAtUtc) <= joinedOnOrBefore);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(x => x.FullName.Contains(term) || x.Email.Contains(term) || x.PhoneNumber.Contains(term));
        }

        var totalItems = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(x => x.FullName)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new ClubMemberRosterItemResponse(
                x.Id, x.UserId, x.FullName, x.Email, x.PhoneNumber,
                x.Role, x.Status, x.ReviewedAtUtc ?? x.RequestedAtUtc))
            .ToListAsync(cancellationToken);

        return Results.Ok(new PagedClubMemberRosterResponse(
            rows, page, pageSize, totalItems,
            totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)pageSize)));
    }

    private static async Task<IResult> ResolveRosterMembers(
        int clubId,
        ResolveClubMemberRosterRequest request,
        ClubDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!await db.CanManageMembershipsAsync(clubId, user, cancellationToken, httpContext))
            return Results.Forbid();

        var memberIds = request.MemberIds?.Where(id => id > 0).Distinct().ToArray() ?? [];
        var userIds = request.UserIds?.Where(id => id > 0).Distinct().ToArray() ?? [];

        if (memberIds.Length == 0 && userIds.Length == 0)
        {
            return Results.BadRequest(new { message = "Provide between 1 and 500 unique member IDs or user IDs." });
        }

        if (memberIds.Length > 500 || userIds.Length > 500)
        {
            return Results.BadRequest(new { message = "Cannot query more than 500 IDs at once." });
        }

        var cutoff = request.JoinedOnOrBefore ?? DateTimeOffset.MaxValue;
        var query = db.ClubMemberships.AsNoTracking()
            .Where(x => x.ClubId == clubId
                && x.Status == ClubMembershipStatuses.Approved
                && (x.ReviewedAtUtc ?? x.RequestedAtUtc) <= cutoff);

        // SEC-F11: Filter exclusively by active approved club memberships
        if (memberIds.Length > 0 && userIds.Length > 0)
        {
            query = query.Where(x => memberIds.Contains(x.Id) || userIds.Contains(x.UserId));
        }
        else if (memberIds.Length > 0)
        {
            query = query.Where(x => memberIds.Contains(x.Id));
        }
        else
        {
            query = query.Where(x => userIds.Contains(x.UserId));
        }

        var rows = await query
            .OrderBy(x => x.FullName)
            .Select(x => new ClubMemberRosterItemResponse(
                x.Id, x.UserId, x.FullName, x.Email, x.PhoneNumber,
                x.Role, x.Status, x.ReviewedAtUtc ?? x.RequestedAtUtc))
            .ToListAsync(cancellationToken);

        return Results.Ok(rows);
    }
}
