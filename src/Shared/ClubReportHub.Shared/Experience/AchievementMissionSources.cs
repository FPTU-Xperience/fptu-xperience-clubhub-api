namespace ClubReportHub.Shared.Experience;

public sealed record MissionActivityQuery(int ClubId, string CampusCode, string[] SemesterIds, int[] ActivityIds,
    string? Search = null, int Page = 1);
public sealed record MissionActivityOption(int Id, string Title);
public sealed record MissionActivityPage(MissionActivityOption[] Items, bool HasMore);
public sealed record MissionAttendanceQuery(MissionActivityQuery Scope, int[] UserIds, int AfterUserId = 0);
public sealed record MissionAttendanceRow(int UserId, int ActivityId, DateTimeOffset AttendedAt);
public sealed record MissionAttendancePage(MissionAttendanceRow[] Items, int NextUserId);
