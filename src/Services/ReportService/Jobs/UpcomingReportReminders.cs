using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportService.Data;
using ReportService.Models;
using static ClubReportHub.Shared.Events.InboxDeadlineReminderEvent;

namespace ReportService.Jobs;

public sealed class UpcomingReportReminders(ReportDbContext db, ClubExperienceAuthorityClient clubs,
    TimeProvider clock, ILogger<UpcomingReportReminders> logger)
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    [DisableConcurrentExecution(60)]
    public async Task QueueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = DateOnly.FromDateTime(now.ToOffset(VietnamOffset).Date);
        var deadline = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), VietnamOffset).ToUniversalTime();
        var lead = LeadMinutes(now, deadline);
        if (lead is null) return;

        var periodDeadlines = await db.ReportingDeadlines.AsNoTracking()
            .Where(row => row.IsActive && row.DueDate == day).ToListAsync(ct);
        foreach (var period in periodDeadlines)
        {
            var id = IdFor(ReportingPeriodDue, period.Id, deadline, lead.Value);
            if (!await db.OutboxMessages.AnyAsync(row => row.Id == id, ct))
                db.AddOutboxMessage(new InboxDeadlineReminderEvent(id, now, ReportingPeriodDue, period.Id,
                    "Kỳ nộp báo cáo sắp kết thúc", $"Hạn nộp báo cáo kỳ {period.Period} là hết ngày {day:dd/MM/yyyy}.",
                    deadline, [], AuthRoles.StudentAffairsAdmin), RoutingKey);
        }
        await db.SaveChangesAsync(ct);

        var reports = await db.Reports.AsNoTracking()
            .Where(row => row.Status == ReportStatuses.Draft || row.Status == ReportStatuses.Rejected)
            .Where(row => db.ReportingDeadlines.Any(period => period.Period == row.Period && period.IsActive && period.DueDate == day)
                || (row.DueDate == day && !db.ReportingDeadlines.Any(period => period.Period == row.Period)))
            .Select(row => new { row.Id, row.ClubId, row.ClubName, row.Period }).ToListAsync(ct);

        foreach (var group in reports.GroupBy(report => report.ClubId))
        {
            var candidates = group.Select(report => (Report: report, Id: IdFor(ReportDue, report.Id, deadline, lead.Value))).ToArray();
            var ids = candidates.Select(item => item.Id).ToArray();
            var sent = (await db.OutboxMessages.Where(row => ids.Contains(row.Id)).Select(row => row.Id).ToListAsync(ct)).ToHashSet();
            if (sent.Count == ids.Length) continue;

            int[] recipients;
            try
            {
                if (await clubs.GetAsync(group.Key, null, ct) is not { IsActive: true }) continue;
                recipients = (await clubs.ManagerIdsAsync(group.Key, ct)).Where(id => id > 0).Distinct().ToArray();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning(ex, "Could not resolve report recipients for club {ClubId}. The next pass will retry.", group.Key);
                continue;
            }
            if (recipients.Length == 0) continue;

            foreach (var (report, id) in candidates.Where(item => !sent.Contains(item.Id)))
                db.AddOutboxMessage(new InboxDeadlineReminderEvent(id, now, ReportDue, report.Id,
                    "Báo cáo sắp đến hạn", $"Báo cáo kỳ {report.Period} của {report.ClubName} cần nộp trước khi hết ngày {day:dd/MM/yyyy}.",
                    deadline, recipients), RoutingKey);

            await db.SaveChangesAsync(ct);
        }
    }
}
