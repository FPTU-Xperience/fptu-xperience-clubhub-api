using Microsoft.EntityFrameworkCore;

namespace AdminService.Data;

public sealed class ActivityClubReward
{
    public int ActivityId { get; set; }
    public int ClubId { get; set; }
    public Guid RewardId { get; set; }
}

public sealed class ClubTenureReward
{
    public int ClubId { get; set; }
    public Guid RewardId { get; set; }
    public int Months { get; set; }
}

internal static class ClubRewardPlacementModel
{
    internal static void Apply(ModelBuilder model)
    {
        model.Entity<ActivityClubReward>(entity =>
        {
            entity.ToTable("ActivityClubRewards");
            entity.HasKey(x => new { x.ActivityId, x.RewardId });
            entity.HasOne<ClubReward>().WithMany().HasForeignKey(x => x.RewardId);
        });
        model.Entity<ClubTenureReward>(entity =>
        {
            entity.ToTable("ClubTenureRewards", table =>
                table.HasCheckConstraint("CK_ClubTenureReward_Months", "[Months] BETWEEN 1 AND 120"));
            entity.HasKey(x => new { x.ClubId, x.RewardId });
            entity.HasOne<ClubReward>().WithMany().HasForeignKey(x => x.RewardId);
        });
    }
}
