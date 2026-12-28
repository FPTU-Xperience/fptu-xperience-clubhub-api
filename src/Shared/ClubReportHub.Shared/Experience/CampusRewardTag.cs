namespace ClubReportHub.Shared.Experience;

public static class CampusRewardTag
{
    public const string Condition = "TAGGED_ATTENDANCE";

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Any(char.IsControl)) return null;
        var label = value.Trim();
        if (label.StartsWith('#')) label = label[1..].TrimStart();
        return DiscoveryTags.TryNormalize(new(Custom: [label]), true, out var selection)
            ? selection.Custom!.Single() : null;
    }

    public static bool Matches(DiscoveryTag tag, string label) =>
        (tag.Kind is "category" or "experience" or "custom") && tag.Id != "activity-category:other"
        && string.Equals(tag.Label, label, StringComparison.OrdinalIgnoreCase);
}

public sealed record TaggedRewardAttendanceQuery(string CampusCode, string[] SemesterIds, string ActivityTag,
    int[] ClubIds, int AfterActivityId);
public sealed record TaggedRewardAttendance(int ActivityId, int UserId);
public sealed record TaggedRewardAttendancePage(TaggedRewardAttendance[] Items, int NextActivityId);
