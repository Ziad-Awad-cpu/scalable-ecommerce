using Microsoft.EntityFrameworkCore;

namespace Notifications.Worker.Data;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options) : DbContext(options)
{

    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NotificationDelivery>(entity => {
            // Table Name
            entity.ToTable("NotificationDeliveries");
            
            // Primary key
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();

            entity.HasIndex(x => x.EventId).IsUnique();

            entity.Property(x => x.LastError).HasMaxLength(2000);

            entity.HasIndex(x => new { x.SentAtUtc, x.NextAttemptAtUtc, x.CreatedAtUtc });

            entity.Property(x => x.ProviderEmailId).HasMaxLength(200);

            entity.Property(x => x.ReviewReason).HasMaxLength(200);

            entity.Property(x => x.RecipientEmail).HasMaxLength(320);
        });
    }

}
