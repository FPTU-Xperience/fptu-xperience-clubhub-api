using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Rosters;
using ClubReportHub.Shared.Experience;
using ClubService.Data;
using ClubService.Models;
using ClubService.Services;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;
using static ClubService.Services.ClubRolloverWorkflow;

namespace ClubService.Endpoints;

public static partial class ClubRolloverEndpoints
{
    public static void MapClubRolloverEndpoints(this IEndpointRouteBuilder app)
    {
        var clubs = app.MapGroup("/api/clubs/{clubId:int}").RequireAuthorization(AuthPolicies.BusinessAccess)
            .AddEndpointFilter<RosterExceptionFilter>().WithTags("Semester continuity");
        clubs.MapGet("/rollovers", History);
        clubs.MapPost("/rollovers/preview", Preview);
        clubs.MapPost("/rollovers/{previewId:guid}/commit", Commit);
        clubs.MapGet("/emergency-candidates", Candidates);
        clubs.MapGet("/emergency-nominations", Nominations);
        clubs.MapPost("/emergency-nominations", Nominate);
        clubs.MapPost("/emergency-nominations/{id:guid}/cancel", CancelNomination);
        clubs.MapPost("/emergency-nominations/{id:guid}/decision", DecideNomination);
        app.MapGet("/api/clubs/emergency-nominations/me", OwnNominations).RequireAuthorization(AuthPolicies.BusinessAccess)
            .AddEndpointFilter<RosterExceptionFilter>();
        app.MapGet("/api/internal/experience/clubs/{clubId:int}/pauses/{id:guid}", PauseProof).AllowAnonymous().ExcludeFromDescription();
    }
    private sealed record PreviewInput(string FromSemesterId, string ToSemesterId, Guid ExpectedClubVersion);
    private sealed record CommitInput(string ExpectedSourceFingerprint, string Reason);
    private static object Summary(RolloverPlan plan) => new
    {
        plan.ClubId, plan.ClubName, plan.CampusCode, plan.ClubVersion,
        fromSemesterId = plan.Rosters.Previous.SemesterId, toSemesterId = plan.Rosters.Current.SemesterId,
        previousRosterRevision = plan.Rosters.Previous.RevisionId, currentRosterRevision = plan.Rosters.Current.RevisionId,
        previousRosterVersion = plan.Rosters.Previous.Version, currentRosterVersion = plan.Rosters.Current.Version,
        plan.Members, endedMemberCount = plan.Members.Count(x => x.WillEnd), plan.PreviousOwnerId, plan.SuccessorId, plan.SuccessorName, plan.LeadershipAction,
        sourceFingerprint = plan.Fingerprint
    };

    private static async Task<IResult> Preview(int clubId, PreviewInput input, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        var club = await Reviewer(clubId, db, http, ct);
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            await db.Entry(club).ReloadAsync(ct);
            Check(club.ConcurrencyToken == input.ExpectedClubVersion, 409, "STALE_CLUB", "Reload the current club before preview.");
            var plan = await Plan(club, input.FromSemesterId, input.ToSemesterId, db, http, ct);
            var row = new ClubRolloverPreview { ClubId = clubId, ActorId = http.User.GetUserId(), FromSemesterId = plan.Rosters.Previous.SemesterId,
                ToSemesterId = plan.Rosters.Current.SemesterId, SourceFingerprint = plan.Fingerprint, SnapshotJson = Json(plan),
                CreatedAtUtc = Now(http), ExpiresAtUtc = Now(http).AddHours(1) };
            db.Add(row);
            return Results.Ok(new { previewId = row.Id, row.ExpiresAtUtc, plan = Summary(plan) });
        }, ct);
    }
    private static async Task<IResult> Commit(int clubId, Guid previewId, CommitInput input, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        await Reviewer(clubId, db, http, ct);
        Check(input.Reason?.Trim().Length is >= 5 and <= 1000, 400, "REASON_REQUIRED", "Provide a reason of 5–1000 characters.");
        return await ApiOperations.ExecuteAsync(http, db, input, async () =>
        {
            var club = await Reviewer(clubId, db, http, ct); await db.Entry(club).ReloadAsync(ct);
            var preview = await db.Set<ClubRolloverPreview>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == previewId && x.ClubId == clubId, ct);
            Check(preview is not null && preview.ActorId == http.User.GetUserId(), 404, "ROLLOVER_PREVIEW_NOT_FOUND", "Use a preview created by the current reviewer.");
            Check(preview!.ExpiresAtUtc > Now(http) && input.ExpectedSourceFingerprint == preview.SourceFingerprint,
                409, "ROLLOVER_PREVIEW_EXPIRED", "Reload a current rollover preview.");
            var plan = await Plan(club, preview.FromSemesterId, preview.ToSemesterId, db, http, ct);
            Check(plan.Fingerprint == preview.SourceFingerprint, 409, "ROLLOVER_SOURCE_CHANGED", "Roster, leadership or membership changed after preview. Create a fresh preview.");
            await Apply(plan, club, input.Reason!.Trim(), preview.Id, db, http, ct);
            return Results.Ok(new { transitionId = preview.Id, clubVersion = club.ConcurrencyToken,
                lifecycleStatus = club.IsActive ? "ACTIVE" : "PAUSED", committedAtUtc = Now(http), plan = Summary(plan) });
        }, ct);
    }
    private static async Task<IResult> PauseProof(int clubId, Guid id, ClubDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        var row = await db.Set<ClubSemesterTransition>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.ClubId == clubId, ct);
        if (row is null) return Results.NotFound();
        var plan = JsonSerializer.Deserialize<RolloverPlan>(row.SnapshotJson, ClubGovernancePolicy.Json)!;
        if (plan.LeadershipAction != "PAUSE") return Results.NotFound();
        var resumed = await db.Set<ClubEmergencyNomination>().AsNoTracking().Where(x => x.PauseTransitionId == id && x.Status == "ACCEPTED")
            .Select(x => x.DecidedAtUtc).ToArrayAsync(ct);
        return Results.Ok(new ClubPauseProof(id, clubId, plan.CampusCode, row.CommittedAtUtc, resumed.Length == 0 ? null : resumed.Min()));
    }
    private static async Task<IResult> History(int clubId, int? page, ClubDbContext db, HttpContext http, CancellationToken ct)
    {
        if (http.User.IsInRole(AuthRoles.Admin) || http.User.IsInRole(AuthRoles.StudentAffairsAdmin)) await Reviewer(clubId, db, http, ct);
        else Check(await ClubGovernancePolicy.HasLeadership(db, clubId, http, ct), 403, "CLUB_LEADERSHIP_REQUIRED", "Current club leadership authority is required.");
        var current = page ?? 1; Check(current is >= 1 and <= 100000, 400, "INVALID_PAGE", "Use a positive history page.");
        var query = db.Set<ClubSemesterTransition>().AsNoTracking().Where(x => x.ClubId == clubId);
        var rows = await query.OrderByDescending(x => x.CommittedAtUtc).ThenBy(x => x.Id).Skip((current - 1) * 20).Take(20).ToArrayAsync(ct);
        return Results.Ok(new { page = current, pageSize = 20, total = await query.CountAsync(ct), items = rows.Select(x => new
        {
            x.Id, x.ActorId, x.CommittedAtUtc, x.Reason,
            plan = Summary(JsonSerializer.Deserialize<RolloverPlan>(x.SnapshotJson, ClubGovernancePolicy.Json)!)
        }) });
    }
}
