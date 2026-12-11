using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Events.InboxDeadlineReminderEvent;

namespace ActivityService.Services;

internal sealed class ActivityStartReminders(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<ActivityStartReminders> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions OutboxJson = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
                await QueueAsync(db, clock.GetUtcNow(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not queue activity start reminders. The next pass will retry.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal static async Task QueueAsync(ActivityDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var latestStart = now.AddMinutes(ActivityReminderPreference.DefaultLeadMinutes);
        var activities = await db.Activities.AsNoTracking()
            .Where(row => row.Status == ActivityStatuses.Scheduled && row.StartTimeUtc > now && row.StartTimeUtc <= latestStart
                && (row.PublicationStatus == "LEGACY" || row.PublicationStatus == "PUBLISHED" || row.PublicationStatus == "CLOSED"))
            .Select(row => new { row.Id, row.Title, row.StartTimeUtc, row.CreatedByUserId, row.ClubId }).ToListAsync(ct);

        foreach (var activity in activities)
        {
            var participants = await db.ActivityParticipants.AsNoTracking()
                .Where(row => row.ActivityId == activity.Id && row.CancelledAtUtc == null)
                .Select(row => row.UserId).ToArrayAsync(ct);
            var staff = await db.Set<ActivityStaffAssignment>().AsNoTracking()
                .Where(row => row.ActivityId == activity.Id && row.Status == "ASSIGNED" && row.CancelledAt == null)
                .Select(row => row.UserId).ToArrayAsync(ct);
            var recipients = participants.Concat(staff).Append(activity.CreatedByUserId).Where(id => id > 0).Distinct().ToArray();
            if (recipients.Length == 0) continue;

            var preferences = await db.ActivityReminderPreferences.AsNoTracking().Where(row => recipients.Contains(row.UserId))
                .ToDictionaryAsync(row => row.UserId, row => row.LeadMinutes, ct);
            var remainingMinutes = (activity.StartTimeUtc - now).TotalMinutes;
            var due = recipients.Where(userId => remainingMinutes <=
                    preferences.GetValueOrDefault(userId, ActivityReminderPreference.DefaultLeadMinutes))
                .ToDictionary(userId => ReminderId(activity.Id, userId), userId => userId);
            if (due.Count == 0) continue;

            // Older grouped reminders may already be queued for this start time during a rollout.
            var candidateIds = due.Keys.Concat([
                IdFor(ActivityStarting, activity.Id, activity.StartTimeUtc, ActivityReminderPreference.ShortLeadMinutes),
                IdFor(ActivityStarting, activity.Id, activity.StartTimeUtc, ActivityReminderPreference.DefaultLeadMinutes),
            ]).ToArray();
            var queued = await db.OutboxMessages.AsNoTracking().Where(row => candidateIds.Contains(row.Id))
                .Select(row => new { row.Id, row.Payload }).ToListAsync(ct);
            foreach (var row in queued)
            {
                if (due.Remove(row.Id)) continue;
                var previous = JsonSerializer.Deserialize<InboxDeadlineReminderEvent>(row.Payload, OutboxJson);
                foreach (var userId in previous?.RecipientUserIds ?? []) due.Remove(ReminderId(activity.Id, userId));
            }

            var start = activity.StartTimeUtc.ToOffset(TimeSpan.FromHours(7));
            foreach (var (eventId, userId) in due)
            {
                db.AddOutboxMessage(new InboxDeadlineReminderEvent(eventId, now, ActivityStarting, activity.Id,
                    "Hoạt động sắp bắt đầu", $"{activity.Title} bắt đầu lúc {start:HH:mm} ngày {start:dd/MM/yyyy}.",
                    activity.StartTimeUtc, [userId], CampusActivity: activity.ClubId == 0), RoutingKey);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static Guid ReminderId(int activityId, int userId)
    {
        // The selected lead time and scheduled start can change after this user has been reminded.
        var key = FormattableString.Invariant($"{ActivityStarting}:recipient:{activityId}:{userId}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }
}
