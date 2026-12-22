using Microsoft.EntityFrameworkCore;
using NotificationService.Models;

namespace NotificationService.Data;

public sealed class NotificationDbContext(DbContextOptions<NotificationDbContext> options) : DbContext(options)
{
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationReadReceipt> NotificationReadReceipts => Set<NotificationReadReceipt>();
    public DbSet<ProcessedEvent> ProcessedEvents => Set<ProcessedEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var sqlite = Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
        modelBuilder.Entity<Notification>(entity =>
        {
            entity.Property(x => x.RecipientRole).HasMaxLength(60);
            entity.Property(x => x.RecipientCampus).HasMaxLength(8);
            entity.Property(x => x.EventType).HasMaxLength(100);
            entity.Property(x => x.Title).HasMaxLength(250);
            entity.Property(x => x.Message).HasMaxLength(2000);
            entity.Property(x => x.TargetPath).HasMaxLength(200);
            if (sqlite) entity.Property(x => x.CreatedAtUtc).HasConversion(
                value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            entity.HasIndex(x => new { x.RecipientUserId, x.IsRead, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.RecipientRole, x.IsRead, x.CreatedAtUtc });
        });

        modelBuilder.Entity<NotificationReadReceipt>(entity =>
        {
            entity.HasKey(x => new { x.UserId, x.NotificationId });
            entity.HasOne<Notification>().WithMany().HasForeignKey(x => x.NotificationId);
        });

        modelBuilder.Entity<ProcessedEvent>(entity =>
        {
            entity.HasKey(x => x.EventId);
            entity.Property(x => x.RoutingKey).HasMaxLength(100);
            entity.HasIndex(x => x.ProcessedAtUtc);
        });

        modelBuilder.Entity<MobilePushDevice>(entity =>
        {
            entity.ToTable("MobilePushDevices");
            entity.Property(x => x.Id).ValueGeneratedNever();
            if (sqlite) entity.Property(x => x.RegisteredAtUtc).HasConversion(
                value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            var token = entity.Property(x => x.Token).HasMaxLength(200).IsUnicode(false);
            if (Database.IsSqlServer()) token.UseCollation("Latin1_General_100_BIN2");
            entity.HasIndex(x => x.Token).IsUnique().HasFilter("[Token] IS NOT NULL");
            entity.HasIndex(x => x.RegistrationId).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.ExpiresAtMs });
        });

        modelBuilder.Entity<MobilePushDelivery>(entity =>
        {
            entity.ToTable("MobilePushDeliveries");
            entity.HasKey(x => new { x.NotificationId, x.RegistrationId });
            entity.Property(x => x.State).HasMaxLength(12).IsUnicode(false);
            entity.Property(x => x.ReceiptId).HasMaxLength(64).IsUnicode(false);
            entity.HasOne<Notification>().WithMany().HasForeignKey(x => x.NotificationId);
        });
    }
}
