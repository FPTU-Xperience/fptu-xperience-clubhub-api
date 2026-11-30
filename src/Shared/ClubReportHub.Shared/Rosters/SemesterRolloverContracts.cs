namespace ClubReportHub.Shared.Rosters;

public sealed record RolloverRosterSnapshot(Guid SemesterKey, string SemesterId, string CampusCode,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool IsActive, Guid RevisionId, Guid Version,
    string Source, IReadOnlyList<int> ActiveUserIds);
public sealed record RolloverRosterPair(RolloverRosterSnapshot Previous, RolloverRosterSnapshot Current);
