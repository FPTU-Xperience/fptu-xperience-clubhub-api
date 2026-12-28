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
        app.MapPost("/api/internal/campus-rewards/tagged-attendance", TaggedAttendanceAsync)
            .AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> TaggedAttendanceAsync(TaggedRewardAttendanceQuery input,
        ActivityDbContext db, HttpContext http, IConfiguration config, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, config)) return Results.Unauthorized();
        var tag = CampusRewardTag.Normalize(input.ActivityTag);
        if (tag is null || string.IsNullOrWhiteSpace(input.CampusCode) || input.CampusCode.Length > 20
            || input.SemesterIds is not { Length: > 0 and <= 2 }
            || input.ClubIds is not { Length: <= 2000 } || input.ClubIds.Any(id => id <= 0)
            || input.AfterActivityId < 0) return Results.BadRequest();

        var attendance = AchievementMissionSourceEndpoints.VerifiedAttendance(db);
        var candidates = await db.Activities.AsNoTracking()
            .Where(x => x.Id > input.AfterActivityId && x.SemesterId != null && input.SemesterIds.Contains(x.SemesterId)
                && (x.ClubId == 0 && x.OrganizerCampusCode == input.CampusCode || input.ClubIds.Contains(x.ClubId))
                && x.PublicationStatus != "DRAFT" && x.PublicationStatus != "CANCELLED"
                && x.Status != ActivityStatuses.Cancelled && x.Status != ActivityStatuses.Postponed
                && attendance.Any(a => a.ActivityId == x.Id))
            .OrderBy(x => x.Id).Take(100)
            .Select(x => new { x.Id, x.TagSelectionJson, x.PillarWeightsJson }).ToArrayAsync(ct);
        if (candidates.Length == 0) return Results.Ok(new TaggedRewardAttendancePage([], 0));
        var matchingIds = candidates.Where(x =>
            DiscoveryTags.ForActivity(x.TagSelectionJson,
                JsonSerializer.Deserialize<List<PillarWeight>>(x.PillarWeightsJson, ActivitySessionEndpoints.JsonOptions) ?? [])
                .Any(entry => CampusRewardTag.Matches(entry, tag)))
            .Select(x => x.Id).ToArray();
        var verified = matchingIds.Length == 0 ? [] : await attendance.Where(x => matchingIds.Contains(x.ActivityId))
            .Select(x => new TaggedRewardAttendance(x.ActivityId, x.UserId)).Distinct().ToArrayAsync(ct);
        return Results.Ok(new TaggedRewardAttendancePage(verified, candidates[^1].Id));
    }
}
