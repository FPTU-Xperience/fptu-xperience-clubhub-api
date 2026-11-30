using ClubService.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ClubService.Data;

internal static class ClubRolloverModel
{
    internal static void Apply(ModelBuilder model, string? provider)
    {
        model.Entity<ClubRolloverPreview>(e =>
        {
            e.HasKey(x => x.Id); e.HasIndex(x => new { x.ClubId, x.CreatedAtUtc });
            e.Property(x => x.SourceFingerprint).HasMaxLength(64);
            e.Property(x => x.FromSemesterId).HasMaxLength(40); e.Property(x => x.ToSemesterId).HasMaxLength(40);
            e.HasOne<Club>().WithMany().HasForeignKey(x => x.ClubId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<ClubSemesterTransition>(e =>
        {
            e.HasKey(x => x.Id); e.HasIndex(x => new { x.ClubId, x.TargetSemesterKey }).IsUnique();
            e.Property(x => x.FromSemesterId).HasMaxLength(40); e.Property(x => x.ToSemesterId).HasMaxLength(40); e.Property(x => x.Reason).HasMaxLength(1000);
            e.HasOne<Club>().WithMany().HasForeignKey(x => x.ClubId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<ClubEmergencyNomination>(e =>
        {
            e.HasKey(x => x.Id); e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.ClubId).IsUnique().HasFilter("[Status] = 'PENDING'");
            e.HasIndex(x => new { x.UserId, x.Status });
            e.Property(x => x.Status).HasMaxLength(20); e.Property(x => x.StudentName).HasMaxLength(200);
            e.Property(x => x.SemesterId).HasMaxLength(40); e.Property(x => x.Reason).HasMaxLength(1000);
            e.HasOne<Club>().WithMany().HasForeignKey(x => x.ClubId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ClubSemesterTransition>().WithMany().HasForeignKey(x => x.PauseTransitionId).OnDelete(DeleteBehavior.Restrict);
        });
        if (provider == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var date = new ValueConverter<DateTimeOffset, long>(value => value.UtcTicks, value => new(value, TimeSpan.Zero));
            var optional = new ValueConverter<DateTimeOffset?, long?>(value => value.HasValue ? value.Value.UtcTicks : null, value => value.HasValue ? new(value.Value, TimeSpan.Zero) : null);
            model.Entity<ClubRolloverPreview>().Property(x => x.CreatedAtUtc).HasConversion(date);
            model.Entity<ClubRolloverPreview>().Property(x => x.ExpiresAtUtc).HasConversion(date);
            model.Entity<ClubSemesterTransition>().Property(x => x.CommittedAtUtc).HasConversion(date);
            model.Entity<ClubEmergencyNomination>().Property(x => x.ProposedAtUtc).HasConversion(date);
            model.Entity<ClubEmergencyNomination>().Property(x => x.DecidedAtUtc).HasConversion(optional);
            model.Entity<Club>().Property(x => x.PausedAtUtc).HasConversion(optional);
        }
    }
}
