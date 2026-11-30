using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;

namespace AdminService.Endpoints;

public static partial class SemesterRosterEndpoints
{
    private static async Task<IResult> RolloverSource(string fromSemesterId, string toSemesterId, string campusCode,
        AdminDbContext db, IConfiguration configuration, HttpContext http, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        Check(CampusCodes.FiveCampuses.Contains(campusCode), 400, "INVALID_CAMPUS", "Choose one canonical campus.");
        var from = await SemesterRosterWorkflow.Semester(fromSemesterId, db, ct);
        var to = await SemesterRosterWorkflow.Semester(toSemesterId, db, ct);
        Check(from.StartDate.HasValue && from.EndDate.HasValue && to.StartDate.HasValue && to.EndDate.HasValue
            && from.StartDate < to.StartDate && from.Id != to.Id && to.IsActive,
            409, "ROLLOVER_SEMESTERS_NOT_READY", "Choose an active target semester after a dated previous semester.");
        var calendar = await db.Semesters.AsNoTracking().Select(x => new { x.Id, x.StartDate }).ToArrayAsync(ct);
        Check(!calendar.Any(x => x.Id != from.Id && x.Id != to.Id && x.StartDate >= from.StartDate && x.StartDate <= to.StartDate),
            409, "CONSECUTIVE_SEMESTERS_REQUIRED", "The two semesters must be consecutive in the configured academic calendar.");
        async Task<RolloverRosterSnapshot> Snapshot(Semester semester)
        {
            // A preview must never trigger lazy carry-forward or manufacture an empty roster.
            var header = await db.Set<SemesterRoster>().AsNoTracking().SingleOrDefaultAsync(x => x.SemesterId == semester.Id && x.CampusCode == campusCode, ct);
            Check(header is not null, 409, "ROLLOVER_ROSTER_UNAVAILABLE", "Commit or explicitly carry forward both semester rosters first.");
            var revision = await db.Set<SemesterRosterRevision>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == header!.RevisionId && x.RosterId == header.Id, ct);
            Check(revision is not null, 409, "ROLLOVER_ROSTER_UNAVAILABLE", "The committed roster revision is unavailable.");
            var active = await db.Set<SemesterRosterRow>().AsNoTracking().Where(x => x.RevisionId == revision!.Id && x.Active)
                .OrderBy(x => x.UserId).Select(x => x.UserId).ToArrayAsync(ct);
            return new(semester.Id, semester.SemesterCode, campusCode, semester.StartDate!.Value, semester.EndDate!.Value,
                semester.IsActive, revision!.Id, header!.Version, revision.Source, active);
        }
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new RolloverRosterPair(await Snapshot(from), await Snapshot(to)));
    }
}
