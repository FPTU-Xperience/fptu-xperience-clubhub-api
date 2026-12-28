using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AdminService.Data;

public sealed class AchievementMission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Version { get; set; } = Guid.NewGuid();
    public string CampusCode { get; set; } = "";
    public int ClubId { get; set; }
    public string? SemesterCode { get; set; }
    public Guid? SemesterId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Target { get; set; }
    public int? TenureClubId { get; set; }
    public string? TenureClubName { get; set; }
    public string ActivitiesJson { get; set; } = "[]";
    public Guid RewardId { get; set; }
    public bool Published { get; set; } = true;
    public int CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AchievementMissionAward
{
    public Guid MissionId { get; set; }
    public int UserId { get; set; }
    public Guid ReceiptId { get; set; }
    public DateTimeOffset AwardedAt { get; set; }
}

internal static class AchievementMissionModel
{
    internal static void Apply(ModelBuilder model, string? provider)
    {
        model.Entity<AchievementMission>(entity =>
        {
            entity.ToTable("AchievementMissions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Version).IsConcurrencyToken();
            if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
                entity.Property(x => x.CreatedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
            entity.Property(x => x.CampusCode).HasMaxLength(20);
            entity.Property(x => x.SemesterCode).HasMaxLength(30);
            entity.Property(x => x.Title).HasMaxLength(100);
            entity.Property(x => x.Description).HasMaxLength(1000);
            entity.Property(x => x.Kind).HasMaxLength(20);
            entity.Property(x => x.TenureClubName).HasMaxLength(250);
            entity.HasOne<ClubReward>().WithMany().HasForeignKey(x => x.RewardId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.CampusCode, x.ClubId, x.Published });
        });
        model.Entity<AchievementMissionAward>(entity =>
        {
            entity.ToTable("AchievementMissionAwards");
            entity.HasKey(x => new { x.MissionId, x.UserId });
            entity.HasIndex(x => x.UserId);
            entity.HasOne<AchievementMission>().WithMany().HasForeignKey(x => x.MissionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ClubRewardRedemption>().WithMany().HasForeignKey(x => x.ReceiptId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
