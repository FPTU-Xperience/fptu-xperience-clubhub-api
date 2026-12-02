namespace ClubReportHub.Shared.Experience;

public sealed record ContestPrize(int FromRank, int ToRank, Guid RewardId)
{
    public string? Label { get; init; }
}
public sealed record ContestStanding(int UserId, string DisplayName, decimal Score, int Rank);
public sealed record ContestPrizeDefinition(Guid Id, int ClubId, string Label);
public sealed record ContestAwardProof(int ActivityId, int ClubId, Guid Version, DateTimeOffset FinalizedAt,
    IReadOnlyList<ContestStanding> Standings, IReadOnlyList<ContestPrize> Prizes);
