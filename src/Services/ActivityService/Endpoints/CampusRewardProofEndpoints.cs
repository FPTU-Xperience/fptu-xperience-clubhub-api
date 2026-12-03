using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
namespace ActivityService.Endpoints;
public static class CampusRewardProofEndpoints
{
    public static void MapCampusRewardProofEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/internal/campus-rewards/activities/{activityId:int}", async (int activityId, ActivityDbContext db,
            HttpContext http, IConfiguration config, CancellationToken ct) =>
        {
            if (!VerifiedExperienceRules.InternalRequest(http, config)) return Results.Unauthorized();
            var activity = await db.Activities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == activityId && x.ClubId == 0, ct);
            if (activity is null) return Results.NotFound();
            var available = activity.PublicationStatus is not ("DRAFT" or "CANCELLED") && activity.Status != ActivityStatuses.Cancelled;
            var users = available ? await db.ActivityAttendances.AsNoTracking().Where(x => x.ActivityId == activityId && x.VerificationStatus == "VERIFIED" && (x.SessionId == null || db.Sessions.Any(s => s.Id == x.SessionId && s.ActivityId == activityId && s.Status != "CANCELLED"))).Select(x => x.UserId).Distinct().ToArrayAsync(ct) : [];
            var contest = await db.Set<ActivityContest>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
            var finalized = available && activity.Status == ActivityStatuses.Completed && contest is { Enabled: true, FinalizedAt: not null };
            return Results.Ok(new CampusActivityRewardProof(activity.Id, activity.OrganizerCampusCode ?? "", activity.SemesterId, activity.Title,
                available, contest?.Enabled ?? false, finalized ? contest!.Version : null, finalized ? contest!.FinalizedAt : null,
                users, finalized ? JsonSerializer.Deserialize<ContestStanding[]>(contest!.ResultsJson) ?? [] : []));
        }).AllowAnonymous().ExcludeFromDescription();
    }
}
