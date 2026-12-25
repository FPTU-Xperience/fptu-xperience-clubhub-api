using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ActivityService.Models;

public sealed class ActivityContest
{
    public int ActivityId { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; }
    public bool? RequiresAttendance { get; set; }
    public string? SubmissionUrl { get; set; }
    public decimal AttendancePoints { get; set; }
    public decimal VerifiedActionPoints { get; set; }
    public decimal MaxJudgePoints { get; set; } = 1000;
    public string PrizesJson { get; set; } = "[]";
    public string ResultsJson { get; set; } = "[]";
    public DateTimeOffset? FinalizedAt { get; set; }
    public DateTimeOffset? AwardedAt { get; set; }
    public int UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ActivityContestScore
{
    public long Id { get; set; }
    public int ActivityId { get; set; }
    public int UserId { get; set; }
    public string ActionKey { get; set; } = "";
    public string Kind { get; set; } = "";
    public decimal Score { get; set; }
    public string Reason { get; set; } = "";
    public string Evidence { get; set; } = "";
    public int ActorId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class ActivityContestModel
{
    public static void Apply(ModelBuilder model, string? provider)
    {
        model.Entity<ActivityContest>(e =>
        {
            e.ToTable("ActivityContests");
            e.HasKey(x => x.ActivityId); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.SubmissionUrl).HasMaxLength(1000);
            e.Property(x => x.AttendancePoints).HasPrecision(18, 4);
            e.Property(x => x.VerifiedActionPoints).HasPrecision(18, 4);
            e.Property(x => x.MaxJudgePoints).HasPrecision(18, 4);
            e.HasOne<ClubActivity>().WithOne().HasForeignKey<ActivityContest>(x => x.ActivityId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.Enabled, x.FinalizedAt, x.AwardedAt });
        });
        model.Entity<ActivityContestScore>(e =>
        {
            e.ToTable("ActivityContestScores");
            e.HasKey(x => x.Id); e.Property(x => x.Score).HasPrecision(18, 4);
            e.Property(x => x.ActionKey).HasMaxLength(100); e.Property(x => x.Kind).HasMaxLength(30);
            e.Property(x => x.Reason).HasMaxLength(1000); e.Property(x => x.Evidence).HasMaxLength(1000);
            e.HasOne<ActivityContest>().WithMany().HasForeignKey(x => x.ActivityId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ActivityId, x.UserId, x.ActionKey, x.Id });
        });
        model.Entity<ActivityContestSubmission>(e =>
        {
            e.ToTable("ActivityContestSubmissions");
            e.HasKey(x => x.Id);
            e.Property(x => x.FileName).HasMaxLength(200);
            e.HasOne<ActivityContest>().WithMany().HasForeignKey(x => x.ActivityId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.ActivityId, x.UserId }).IsUnique();
        });
        model.Entity<ActivityContestSubmissionFile>(e =>
        {
            e.ToTable("ActivityContestSubmissionFiles");
            e.HasKey(x => x.SubmissionId);
            e.HasOne<ActivityContestSubmission>().WithOne().HasForeignKey<ActivityContestSubmissionFile>(x => x.SubmissionId);
        });
        foreach (var type in new[] { typeof(ActivityContest), typeof(ActivityContestScore), typeof(ActivityContestSubmission) })
            foreach (var property in type.GetProperties().Where(x => x.PropertyType == typeof(DateTimeOffset) || x.PropertyType == typeof(DateTimeOffset?)))
                if (provider == "Microsoft.EntityFrameworkCore.Sqlite") model.Entity(type).Property(property.Name).HasConversion(new DateTimeOffsetToBinaryConverter());
                else model.Entity(type).Property(property.Name).HasPrecision(7);
    }
}
