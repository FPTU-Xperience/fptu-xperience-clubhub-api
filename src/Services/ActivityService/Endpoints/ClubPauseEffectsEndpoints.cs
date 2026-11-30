using ActivityService.Data;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Data;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

internal static class ClubPauseEffectsEndpoints
{
    internal static void MapClubPauseEffectsEndpoints(this IEndpointRouteBuilder app) =>
        SafeGroup(app, "/api/activities/clubs/{clubId:int}/pause-effects").MapGet("/{id:guid}", Read);

    private static async Task<IResult> Read(int clubId, Guid id, ActivityDbContext db, HttpContext http, CancellationToken ct)
        {
            if (!http.User.IsInRole(AuthRoles.Admin) && !http.User.IsInRole(AuthRoles.StudentAffairsAdmin))
                return ApiOperations.Error(403, "CAMPUS_REVIEW_REQUIRED", "Campus staff authority is required.");
            var actor = http.User.GetUserId();
            var profile = (await http.RequestServices.GetRequiredService<CurrentUserProfileClient>().GetAsync([actor], ct)).GetValueOrDefault(actor);
            var proof = await http.RequestServices.GetRequiredService<ClubExperienceAuthorityClient>().PauseAsync(clubId, id, ct);
            if (profile is not { IsActive: true, IsLocked: false } || !http.User.IsInRole(AuthRoles.Admin) && profile.CampusCode != proof.CampusCode)
                return ApiOperations.Error(403, "CAMPUS_SCOPE_DENIED", "Current staff campus must match the paused club.");
            var processed = await db.ExperienceInbox.AsNoTracking().AnyAsync(x => x.EventId == id, ct);
            return Results.Ok(new { pauseId = id, status = processed ? "APPLIED" : "PENDING", proof.PausedAtUtc, proof.ReactivatedAtUtc });
        }
}
