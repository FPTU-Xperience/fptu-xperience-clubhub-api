using ActivityService.Models;

namespace ActivityService.Services;

internal static class ActivityRegistrationRules
{
    internal static string? WindowBlocker(ClubActivity activity, DateTimeOffset now)
    {
        if (activity.Status != ActivityStatuses.Scheduled)
            return activity.Status switch
            {
                ActivityStatuses.Cancelled => "ACTIVITY_CANCELLED",
                ActivityStatuses.Completed => "ACTIVITY_COMPLETED",
                ActivityStatuses.Postponed => "ACTIVITY_POSTPONED",
                _ => "REGISTRATION_CLOSED"
            };
        if (activity.PublicationStatus == "LEGACY") return null;
        if (activity.PublicationStatus != "PUBLISHED")
            return activity.PublicationStatus == "DRAFT" ? "ACTIVITY_NOT_PUBLISHED" : "REGISTRATION_CLOSED";
        if (now >= activity.StartTimeUtc)
            return now >= activity.EndTimeUtc ? "ACTIVITY_COMPLETED" : "ACTIVITY_STARTED";
        if (now < activity.RegistrationOpensAt) return "REGISTRATION_NOT_OPEN";
        if (now >= activity.RegistrationClosesAt) return "REGISTRATION_ENDED";
        return null;
    }
}
