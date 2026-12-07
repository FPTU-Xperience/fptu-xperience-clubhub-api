using System.Security.Cryptography;
using System.Text;

namespace ClubReportHub.Shared.Events;

public sealed record InboxDeadlineReminderEvent(Guid EventId, DateTimeOffset OccurredAtUtc,
    string Kind, int SubjectId, string Title, string Message, DateTimeOffset DeadlineUtc,
    int[] RecipientUserIds, string? RecipientRole = null, bool CampusActivity = false) : IntegrationEvent(EventId, OccurredAtUtc)
{
    public const string RoutingKey = "inbox.deadline.reminder";
    public const string ActivityStarting = "activity.start.reminder";
    public const string ReportDue = "report.submission.reminder";
    public const string ReportingPeriodDue = "report.period.reminder";

    public static int? LeadMinutes(DateTimeOffset now, DateTimeOffset deadline) => (deadline - now).TotalMinutes switch
    {
        > 15 and <= 30 => 30,
        > 0 and <= 15 => 15,
        _ => null
    };

    public static Guid IdFor(string kind, int subjectId, DateTimeOffset deadline, int leadMinutes)
    {
        var key = FormattableString.Invariant($"{kind}:{subjectId}:{deadline.UtcTicks}:{leadMinutes}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }
}
