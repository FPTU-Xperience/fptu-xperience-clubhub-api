using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
namespace AdminService.Data;

public sealed class CampusReward
{
    public const string QuestCompleted = "QUEST_COMPLETED";

    public Guid Id { get; set; }
    public string CampusCode { get; set; } = "";
    public string SemesterId { get; set; } = "";
    public string Condition { get; set; } = "";
    public int? ActivityId { get; set; }
    public Guid? QuestId { get; set; }
    public string? ActivityTag { get; set; }
    public int? FromRank { get; set; }
    public int? ToRank { get; set; }
    public int? Stock { get; set; }

    public int? GetStockLimit() => Condition == QuestCompleted ? null : Stock;
}
public sealed class CampusRewardGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RewardId { get; set; }
    public int UserId { get; set; }
    public Guid ReceiptId { get; set; }
    public string ProofJson { get; set; } = "{}";
    public DateTimeOffset AwardedAt { get; set; }
}
internal static class CampusRewardModel
{
    internal static void Apply(ModelBuilder model, string? provider)
    {
        model.Entity<CampusReward>(e =>
        {
            e.ToTable("CampusRewards"); e.HasKey(x => x.Id);
            e.Property(x => x.CampusCode).HasMaxLength(20); e.Property(x => x.SemesterId).HasMaxLength(30);
            e.Property(x => x.Condition).HasMaxLength(30);
            e.Property(x => x.ActivityTag).HasMaxLength(40);
            e.HasOne<ClubReward>().WithOne().HasForeignKey<CampusReward>(x => x.Id).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CampusCode, x.SemesterId });
        });
        model.Entity<CampusRewardGrant>(e =>
        {
            e.ToTable("CampusRewardGrants"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.RewardId, x.UserId }).IsUnique();
            e.HasOne<CampusReward>().WithMany().HasForeignKey(x => x.RewardId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ClubRewardRedemption>().WithMany().HasForeignKey(x => x.ReceiptId).OnDelete(DeleteBehavior.Restrict);
            if (provider == "Microsoft.EntityFrameworkCore.Sqlite") e.Property(x => x.AwardedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
            else e.Property(x => x.AwardedAt).HasPrecision(7);
        });
    }
}
