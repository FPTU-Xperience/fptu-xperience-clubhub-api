using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Services;

public static class ActivityContestStandings
{
    public static async Task<ContestStanding[]> Read(ActivityDbContext db, ActivityContest contest, CancellationToken ct)
    {
        if (contest.FinalizedAt.HasValue)
            return JsonSerializer.Deserialize<ContestStanding[]>(contest.ResultsJson) ?? [];
        var participants = await db.ActivityParticipants.AsNoTracking()
            .Where(x => x.ActivityId == contest.ActivityId && x.CancelledAtUtc == null).ToArrayAsync(ct);
        var scores = await db.Set<ActivityContestScore>().AsNoTracking().Where(x => x.ActivityId == contest.ActivityId).ToArrayAsync(ct);
        var latest = scores.GroupBy(x => new { x.UserId, x.Kind, x.ActionKey }).Select(x => x.MaxBy(y => y.Id)!).ToArray();
        var attendance = contest.AttendancePoints == 0 && contest.RequiresAttendance != true ? [] : await db.ActivityAttendances.AsNoTracking()
            .Where(x => x.ActivityId == contest.ActivityId && x.VerificationStatus == "VERIFIED" && x.Status == "Present").ToArrayAsync(ct);
        var completed = contest.VerifiedActionPoints == 0 ? [] : await db.Set<ActivityActionCompletion>().AsNoTracking()
            .Where(x => x.ActivityId == contest.ActivityId && x.Status == "VERIFIED").ToArrayAsync(ct);
        var calculated = participants.Select(p =>
        {
            var manual = latest.Where(s => s.UserId == p.UserId).ToArray();
            var attended = attendance.Where(a => a.UserId == p.UserId).Select(a => a.SessionId?.ToString() ?? a.AttendanceDate.ToString()).Distinct().Count();
            var verified = completed.Count(a => a.UserId == p.UserId);
            return new
            {
                p.UserId,
                p.FullName,
                Scored = (contest.RequiresAttendance != true || attended > 0)
                    && (manual.Length > 0 || attended > 0 && contest.AttendancePoints > 0 || verified > 0),
                Score = manual.Sum(s => s.Score) + attended * contest.AttendancePoints + verified * contest.VerifiedActionPoints
            };
        }).ToArray();
        return Rank(calculated.Where(x => x.Scored).Select(x => (x.UserId, x.FullName, x.Score)))
            .Concat(calculated.Where(x => !x.Scored).OrderBy(x => x.UserId).Select(x => new ContestStanding(x.UserId, x.FullName, 0, 0))).ToArray();
    }

    public static ContestStanding[] Rank(IEnumerable<(int UserId, string Name, decimal Score)> rows)
    {
        var ordered = rows.OrderByDescending(x => x.Score).ThenBy(x => x.UserId).ToArray();
        var rank = 0; decimal? previous = null;
        return ordered.Select((x, index) =>
        {
            if (previous != x.Score) rank = index + 1;
            previous = x.Score;
            return new ContestStanding(x.UserId, x.Name, x.Score, rank);
        }).ToArray();
    }
}
