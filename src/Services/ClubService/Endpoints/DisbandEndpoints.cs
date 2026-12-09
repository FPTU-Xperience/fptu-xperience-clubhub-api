using System.Security.Claims;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using ClubService.Contracts;
using ClubService.Data;
using ClubService.Extensions;
using ClubService.Mappers;
using ClubService.Models;
using Microsoft.EntityFrameworkCore;

namespace ClubService.Endpoints;

/// <summary>
/// Endpoints for club disband workflow.
/// Owner sends disband request -> Admin reviews -> Approved/Rejected
/// </summary>
public static class DisbandEndpoints
{
    public static void MapDisbandEndpoints(this WebApplication app)
    {
        app.MapGet("/api/internal/experience/clubs/{clubId:int}/disbands/{requestId:int}", Proof)
            .AllowAnonymous().ExcludeFromDescription();
        var clubs = app.MapGroup("/api/clubs")
            .WithTags("Club Disband")
            .RequireAuthorization(AuthPolicies.BusinessAccess);

        // Owner: Submit disband request
        clubs.MapPost("/{clubId:int}/disband", SubmitDisbandRequest)
            .WithName("SubmitDisbandRequest")
            .WithDescription("Submit a club disband request (Club owner only)");

        // Owner: Get disband request for their club
        clubs.MapGet("/{clubId:int}/disband-request", GetDisbandRequest)
            .WithName("GetDisbandRequest")
            .WithDescription("Get disband request for a club (Club owner only)");

        // Admin: Get all disband requests
        clubs.MapGet("/disband-requests", GetAllDisbandRequests)
            .WithName("GetAllDisbandRequests")
            .WithDescription("Get all pending disband requests (Admin only)")
            .RequireAuthorization(AuthPolicies.StudentAffairsAdministration);

        // Admin: Approve disband request
        clubs.MapPost("/disband-requests/{requestId:int}/approve", ApproveDisbandRequest)
            .WithName("ApproveDisbandRequest")
            .WithDescription("Approve a club disband request (Admin only)")
            .RequireAuthorization(AuthPolicies.StudentAffairsAdministration);

        // Admin: Reject disband request
        clubs.MapPost("/disband-requests/{requestId:int}/reject", RejectDisbandRequest)
            .WithName("RejectDisbandRequest")
            .WithDescription("Reject a club disband request (Admin only)")
            .RequireAuthorization(AuthPolicies.StudentAffairsAdministration);
    }

    /// <summary>
    /// Owner: Submit a disband request for their club.
    /// </summary>
    private static async Task<IResult> SubmitDisbandRequest(
        int clubId,
        DisbandClubRequest request,
        ClubDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        var userName = http.User.GetDisplayName();

        var club = await db.Clubs.FindAsync(new object[] { clubId }, ct);
        if (club is null)
            return Results.NotFound(new { message = "Club not found" });

        if (!club.IsActive)
            return Results.BadRequest(new { message = "Club is already inactive" });

        var isOwner = await db.ClubManagerAssignments.AnyAsync(
            x => x.ClubId == clubId && x.ManagerUserId == userId && x.IsActive, ct);

        if (!isOwner)
            return Results.Forbid();

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 1000)
            return Results.BadRequest(new { message = "Enter a disband reason of up to 1000 characters." });

        var existingRequest = await db.ClubDisbandRequests
            .AnyAsync(x => x.ClubId == clubId && x.Status == ClubDisbandStatuses.Pending, ct);

        if (existingRequest)
            return Results.Conflict(new { message = "A pending disband request already exists for this club" });

        var disbandRequest = new ClubDisbandRequest
        {
            ClubId = clubId,
            RequesterUserId = userId,
            RequesterName = userName,
            Reason = reason,
            Status = ClubDisbandStatuses.Pending,
            RequestedAtUtc = DateTimeOffset.UtcNow
        };

        return await ApiOperations.ExecuteAsync(http, db, new { clubId, reason }, async () =>
        {
            club.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            db.ClubDisbandRequests.Add(disbandRequest);
            await db.SaveChangesAsync(ct);
            return Results.Created(
                $"/api/clubs/disband-requests/{disbandRequest.Id}",
                ClubMappers.ToDisbandRequestResponse(disbandRequest, club.Name));
        }, ct, required: false);
    }

    /// <summary>
    /// Owner: Get the disband request for their club.
    /// </summary>
    private static async Task<IResult> GetDisbandRequest(
        int clubId,
        ClubDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = http.User.GetUserId();

        var isOwner = await db.ClubManagerAssignments.AnyAsync(
            x => x.ClubId == clubId && x.ManagerUserId == userId && x.IsActive, ct);

        if (!isOwner)
            return Results.Forbid();

        var request = await db.ClubDisbandRequests
            .Where(x => x.ClubId == clubId)
            .OrderByDescending(x => x.RequestedAtUtc)
            .FirstOrDefaultAsync(ct);

        if (request is null)
            return Results.Ok(new { message = "No disband request found" });

        var club = await db.Clubs.FindAsync(new object[] { clubId }, ct);

        return Results.Ok(ClubMappers.ToDisbandRequestResponse(request, club?.Name ?? string.Empty));
    }

    /// <summary>
    /// Admin: Get all disband requests.
    /// </summary>
    private static async Task<IResult> GetAllDisbandRequests(
        ClubDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        if (!http.User.IsStudentAffairsAdministrator())
            return Results.Forbid();

        var requests = await db.ClubDisbandRequests
            .AsNoTracking()
            .Include(x => x.Club)
            .OrderByDescending(x => x.RequestedAtUtc)
            .Select(x => ClubMappers.ToDisbandRequestResponse(x, x.Club.Name))
            .ToListAsync(ct);

        return Results.Ok(requests);
    }

    /// <summary>
    /// Admin: Approve a disband request and deactivate the club.
    /// </summary>
    private static async Task<IResult> ApproveDisbandRequest(
        int requestId,
        ApproveDisbandRequest request,
        ClubDbContext db,
        HttpContext http,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        if (!http.User.IsStudentAffairsAdministrator())
            return Results.Forbid();

        var reviewerUserId = http.User.GetUserId();

        var disbandRequest = await db.ClubDisbandRequests
            .Include(x => x.Club)
            .FirstOrDefaultAsync(x => x.Id == requestId, ct);

        if (disbandRequest is null)
            return Results.NotFound(new { message = "Disband request not found" });

        if (disbandRequest.Status != ClubDisbandStatuses.Pending)
            return Results.BadRequest(new { message = $"Request is already {disbandRequest.Status}" });

        disbandRequest.Status = ClubDisbandStatuses.Approved;
        disbandRequest.AdminNote = request.AdminNote;
        disbandRequest.ReviewedByUserId = reviewerUserId;
        var now = DateTimeOffset.UtcNow;
        disbandRequest.ReviewedAtUtc = now;
        disbandRequest.ExecutedAtUtc = now;

        disbandRequest.Club.IsActive = false;
        disbandRequest.Club.DeletedAtUtc = now;
        disbandRequest.Club.DeletedByUserId = reviewerUserId;
        disbandRequest.Club.ConcurrencyToken = Guid.NewGuid();
        db.AddOutboxMessage(new ClubDisbandedEvent(Guid.NewGuid(), now, disbandRequest.ClubId, disbandRequest.Id,
            disbandRequest.Club.CampusCode, reviewerUserId, disbandRequest.Reason ?? "Club disbanded"), ExperienceRoutingKeys.ClubDisbanded);

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return ApiOperations.Error(409, "DISBAND_CHANGED", "Reload the disband request before deciding."); }

        logger.LogInformation(
            "Club {ClubId} ({ClubName}) disbanded and approved by admin {AdminId}",
            disbandRequest.ClubId, disbandRequest.Club.Name, reviewerUserId);

        return Results.Ok(ClubMappers.ToDisbandRequestResponse(disbandRequest, disbandRequest.Club.Name));
    }

    private static async Task<IResult> Proof(int clubId, int requestId, ClubDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        var proof = await db.ClubDisbandRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(row => row.Id == requestId && row.ClubId == clubId && row.Status == ClubDisbandStatuses.Approved
                && row.ExecutedAtUtc.HasValue && row.ReviewedByUserId.HasValue && row.Club.DeletedAtUtc == row.ExecutedAtUtc)
            .Select(row => new ClubDisbandProof(row.Id, row.ClubId, row.Club.CampusCode, row.ReviewedByUserId!.Value, row.ExecutedAtUtc!.Value))
            .SingleOrDefaultAsync(ct);
        return proof is null ? Results.NotFound() : Results.Ok(proof);
    }

    /// <summary>
    /// Admin: Reject a disband request.
    /// </summary>
    private static async Task<IResult> RejectDisbandRequest(
        int requestId,
        ApproveDisbandRequest request,
        ClubDbContext db,
        HttpContext http,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        if (!http.User.IsStudentAffairsAdministrator())
            return Results.Forbid();

        var reviewerUserId = http.User.GetUserId();

        var disbandRequest = await db.ClubDisbandRequests
            .Include(x => x.Club)
            .FirstOrDefaultAsync(x => x.Id == requestId, ct);

        if (disbandRequest is null)
            return Results.NotFound(new { message = "Disband request not found" });

        if (disbandRequest.Status != ClubDisbandStatuses.Pending)
            return Results.BadRequest(new { message = $"Request is already {disbandRequest.Status}" });

        disbandRequest.Status = ClubDisbandStatuses.Rejected;
        disbandRequest.AdminNote = request.AdminNote;
        disbandRequest.ReviewedByUserId = reviewerUserId;
        disbandRequest.ReviewedAtUtc = DateTimeOffset.UtcNow;
        disbandRequest.Club.ConcurrencyToken = Guid.NewGuid();

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return ApiOperations.Error(409, "DISBAND_CHANGED", "Reload the disband request before deciding."); }

        logger.LogInformation(
            "Club {ClubId} disband request rejected by admin {AdminId}",
            disbandRequest.ClubId, reviewerUserId);

        return Results.Ok(ClubMappers.ToDisbandRequestResponse(disbandRequest, disbandRequest.Club.Name));
    }
}
