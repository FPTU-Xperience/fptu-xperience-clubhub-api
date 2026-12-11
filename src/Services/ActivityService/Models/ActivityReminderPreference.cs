namespace ActivityService.Models;

public sealed class ActivityReminderPreference
{
    internal const int ShortLeadMinutes = 15;
    internal const int DefaultLeadMinutes = 30;

    public int UserId { get; init; }
    public int LeadMinutes { get; set; }

    internal static bool Supports(int minutes) => minutes is ShortLeadMinutes or DefaultLeadMinutes;
}
