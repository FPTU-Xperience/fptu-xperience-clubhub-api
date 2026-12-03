namespace ClubReportHub.Shared.Experience;
public sealed record CampusActivityRewardProof(int ActivityId, string CampusCode, string? SemesterId,
    string Title, bool Available, bool ContestEnabled, Guid? ContestVersion, DateTimeOffset? FinalizedAt,
    IReadOnlyList<int> VerifiedUsers, IReadOnlyList<ContestStanding> Standings);
