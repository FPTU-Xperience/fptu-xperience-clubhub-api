using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Events.InboxDeadlineReminderEvent;

namespace ActivityService.Services;

internal sealed class ActivityStartReminders(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration configuration,
    ILogger<ActivityStartReminders> logger) : BackgroundService
{
    private static readonly int[] DefaultLeadMinutes = [15, 30];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
                var leadMinutes = configuration.GetSection("Activities:StartReminderLeadMinutes").Get<int[]>();
                await QueueAsync(db, clock.GetUtcNow(), stoppingToken, leadMinutes);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not queue activity start reminders. The next pass will retry.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static async Task QueueAsync(ActivityDbContext db, DateTimeOffset now, CancellationToken ct,
        int[]? configuredLeadMinutes = null)
    {
        var windows = configuredLeadMinutes?.Where(minutes => minutes > 0).Distinct().Order().ToArray();
        if (windows is not { Length: > 0 }) windows = DefaultLeadMinutes;
        var latestStart = now.AddMinutes(windows[^1]);
        var activities = await db.Activities.AsNoTracking()
            .Where(row => row.Status == ActivityStatuses.Scheduled && row.StartTimeUtc > now && row.StartTimeUtc <= latestStart
                && (row.PublicationStatus == "LEGACY" || row.PublicationStatus == "PUBLISHED" || row.PublicationStatus == "CLOSED"))
            .Select(row => new { row.Id, row.Title, row.StartTimeUtc, row.CreatedByUserId, row.ClubId }).ToListAsync(ct);

        foreach (var activity in activities)
        {
            var remainingMinutes = (activity.StartTimeUtc - now).TotalMinutes;
            var lead = windows.First(minutes => minutes >= remainingMinutes);
            var eventId = IdFor(ActivityStarting, activity.Id, activity.StartTimeUtc, lead);
            if (await db.OutboxMessages.AnyAsync(row => row.Id == eventId, ct)) continue;

            var participants = await db.ActivityParticipants.AsNoTracking()
                .Where(row => row.ActivityId == activity.Id && row.CancelledAtUtc == null)
                .Select(row => row.UserId).ToArrayAsync(ct);
            var staff = await db.Set<ActivityStaffAssignment>().AsNoTracking()
                .Where(row => row.ActivityId == activity.Id && row.Status == "ASSIGNED" && row.CancelledAt == null)
                .Select(row => row.UserId).ToArrayAsync(ct);
            var recipients = participants.Concat(staff).Append(activity.CreatedByUserId).Where(id => id > 0).Distinct().ToArray();
            if (recipients.Length == 0) continue;

            var start = activity.StartTimeUtc.ToOffset(TimeSpan.FromHours(7));
            db.AddOutboxMessage(new InboxDeadlineReminderEvent(eventId, now, ActivityStarting, activity.Id,
                "Hoạt động sắp bắt đầu", $"{activity.Title} bắt đầu lúc {start:HH:mm} ngày {start:dd/MM/yyyy}.",
                activity.StartTimeUtc, recipients, CampusActivity: activity.ClubId == 0), RoutingKey);
        }

        await db.SaveChangesAsync(ct);
    }
}
