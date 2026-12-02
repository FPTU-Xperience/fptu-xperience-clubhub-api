using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AdminService.Data;

public sealed class ActivityContestGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ActivityId { get; set; }
    public int ClubId { get; set; }
    public int UserId { get; set; }
    public int Rank { get; set; }
    public Guid ContestVersion { get; set; }
    public Guid RewardId { get; set; }
    public Guid ReceiptId { get; set; }
    public bool AlreadyOwned { get; set; }
    public DateTimeOffset AwardedAt { get; set; }
}

public static class ActivityContestGrantModel
{
    public static void Apply(ModelBuilder model, string? provider)
    {
        model.Entity<ActivityContestGrant>(e =>
        {
            e.ToTable("ActivityContestGrants"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ActivityId, x.UserId, x.RewardId }).IsUnique();
            e.HasOne<ClubRewardRedemption>().WithMany().HasForeignKey(x => x.ReceiptId).OnDelete(DeleteBehavior.Restrict);
            if (provider == "Microsoft.EntityFrameworkCore.Sqlite") e.Property(x => x.AwardedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
            else e.Property(x => x.AwardedAt).HasPrecision(7);
        });
    }
}
