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
        modelBuilder.Entity<Notification>(entity =>
        {
            entity.Property(x => x.RecipientRole).HasMaxLength(60);
            entity.Property(x => x.RecipientCampus).HasMaxLength(8);
            entity.Property(x => x.EventType).HasMaxLength(100);
            entity.Property(x => x.Title).HasMaxLength(250);
            entity.Property(x => x.Message).HasMaxLength(2000);
            entity.Property(x => x.TargetPath).HasMaxLength(200);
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
    }
}
