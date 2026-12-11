using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NotificationService.Consumers;
using ReportService.Data;
using ReportService.Jobs;
using ReportService.Models;

namespace Backend.StabilizationTests;

public sealed class DeadlineReminderTests
{
    [Fact]
    public async Task ActivityReminderUsesTheRecipientsWindowAndSendsOnce()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 30, 0, TimeSpan.Zero);
        var options = new DbContextOptionsBuilder<ActivityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ActivityDbContext(options);
        db.Activities.AddRange(
            new ClubActivity { Id = 1, StartTimeUtc = start, CreatedByUserId = 10, Title = "Workshop" },
            new ClubActivity { Id = 2, StartTimeUtc = start, CreatedByUserId = 12, Status = ActivityStatuses.Postponed },
            new ClubActivity { Id = 3, StartTimeUtc = start, CreatedByUserId = 12, PublicationStatus = "DRAFT" });
        db.ActivityParticipants.AddRange(
            new ActivityParticipant { ActivityId = 1, UserId = 11 },
            new ActivityParticipant { ActivityId = 1, UserId = 12, CancelledAtUtc = start.AddHours(-2) },
            new ActivityParticipant { ActivityId = 1, UserId = 13 });
        db.Set<ActivityStaffAssignment>().Add(new ActivityStaffAssignment { ActivityId = 1, UserId = 13 });
        db.ActivityReminderPreferences.Add(new ActivityReminderPreference { UserId = 11, LeadMinutes = 15 });
        await db.SaveChangesAsync();
        var reminders = db.OutboxMessages.Where(row => row.EventType == InboxDeadlineReminderEvent.RoutingKey);

        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-31), default);
        Assert.Empty(reminders);
        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-30), default);
        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-29), default);
        Assert.Equal(new int?[] { 10, 13 }, ActivityReminderRecipients(reminders));

        db.ActivityReminderPreferences.Add(new ActivityReminderPreference { UserId = 10, LeadMinutes = 15 });
        await db.SaveChangesAsync();
        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-16), default);
        Assert.Equal(new int?[] { 10, 13 }, ActivityReminderRecipients(reminders));
        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-15), default);
        await ActivityStartReminders.QueueAsync(db, start, default);
        Assert.Equal(new int?[] { 10, 11, 13 }, ActivityReminderRecipients(reminders));

        var activity = await db.Activities.SingleAsync(row => row.Id == 1);
        activity.StartTimeUtc = start.AddHours(2);
        await db.SaveChangesAsync();
        await ActivityStartReminders.QueueAsync(db, activity.StartTimeUtc.AddMinutes(-15), default);
        Assert.Equal(new int?[] { 10, 11, 13 }, ActivityReminderRecipients(reminders));
    }

    [Fact]
    public async Task ActivityReminderPreservesPreviouslyQueuedRecipientsDuringUpgrade()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 30, 0, TimeSpan.Zero);
        var options = new DbContextOptionsBuilder<ActivityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ActivityDbContext(options);
        db.Activities.Add(new ClubActivity { Id = 1, StartTimeUtc = start, CreatedByUserId = 10, Title = "Workshop" });
        db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = 1, UserId = 11 });
        var legacyId = InboxDeadlineReminderEvent.IdFor(InboxDeadlineReminderEvent.ActivityStarting, 1, start, 30);
        db.AddOutboxMessage(new InboxDeadlineReminderEvent(legacyId, start.AddMinutes(-30),
            InboxDeadlineReminderEvent.ActivityStarting, 1, "Workshop reminder", "Workshop starts soon.", start, [10], CampusActivity: true),
            InboxDeadlineReminderEvent.RoutingKey);
        await db.SaveChangesAsync();
        var reminders = db.OutboxMessages.Where(row => row.EventType == InboxDeadlineReminderEvent.RoutingKey);

        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-15), default);
        await ActivityStartReminders.QueueAsync(db, start.AddMinutes(-14), default);
        Assert.Equal(new int?[] { 10, 11 }, ActivityReminderRecipients(reminders));
    }

    private static int?[] ActivityReminderRecipients(IEnumerable<OutboxMessage> reminders)
    {
        return reminders.AsEnumerable().SelectMany(row =>
        {
            using var payload = JsonDocument.Parse(row.Payload);
            Assert.Equal("/activities/1", RedisStreamNotificationConsumer.NotificationTargetPath(row.EventType, payload.RootElement));
            return RedisStreamNotificationConsumer.CreateNotifications(row.EventType, payload.RootElement)
                .Select(notification => notification.RecipientUserId).ToArray();
        }).Order().ToArray();
    }

    [Fact]
    public async Task ReportReminderTracksTheActivePeriodAndUsesVietnamTime()
    {
        var day = new DateOnly(2026, 12, 7);
        var midnight = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var clock = new ReminderClock { Now = midnight.AddMinutes(-30) };
        var options = new DbContextOptionsBuilder<ReportDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ReportDbContext(options);
        db.ReportingDeadlines.AddRange(
            new ReportingDeadline { Id = 1, Period = "FALL", DueDate = day },
            new ReportingDeadline { Id = 2, Period = "DISABLED", DueDate = day, IsActive = false });
        db.Reports.AddRange(
            new Report { Id = 10, ClubId = 1, Period = "FALL", DueDate = day.AddDays(-2), CreatedByUserId = 99 },
            new Report { Id = 11, ClubId = 1, Period = "FALL", DueDate = day, Status = ReportStatuses.Submitted },
            new Report { Id = 12, ClubId = 1, Period = "DISABLED", DueDate = day });
        await db.SaveChangesAsync();

        using var http = new HttpClient(new ClubAuthorityHandler()) { BaseAddress = new Uri("http://club.test/") };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Security:InternalWorkflowToken"] = "test-workflow" }).Build();
        var job = new UpcomingReportReminders(db, new ClubExperienceAuthorityClient(http, config), clock,
            NullLogger<UpcomingReportReminders>.Instance);
        await job.QueueAsync(default);
        await job.QueueAsync(default);
        Assert.Equal(2, db.OutboxMessages.Count());
        clock.Now = midnight.AddMinutes(-15);
        await job.QueueAsync(default);

        var targets = new List<string?>();
        foreach (var row in db.OutboxMessages)
        {
            using var payload = JsonDocument.Parse(row.Payload);
            var target = RedisStreamNotificationConsumer.NotificationTargetPath(row.EventType, payload.RootElement);
            targets.Add(target);
            if (target == "/reports/10")
            {
                var notice = Assert.Single(RedisStreamNotificationConsumer.CreateNotifications(row.EventType, payload.RootElement));
                Assert.Equal(55, notice.RecipientUserId);
            }
        }
        Assert.Equal(new[] { "/ctsv/clubs?view=reports", "/ctsv/clubs?view=reports", "/reports/10", "/reports/10" }, targets.Order().ToArray());
    }

    private sealed class ReminderClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ClubAuthorityHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/manager-ids", StringComparison.Ordinal)
                    ? JsonContent.Create(new[] { 55 })
                    : JsonContent.Create(new ClubExperienceAuthority(1, "Club", "HAN", true, false, null))
            });
    }
}
