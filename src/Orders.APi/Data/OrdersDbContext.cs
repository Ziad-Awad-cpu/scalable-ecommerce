using Microsoft.EntityFrameworkCore;

namespace Orders.Api.Data;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderLine> OrderLines => Set<OrderLine>();

    public DbSet<CheckoutQuote> CheckoutQuotes => Set<CheckoutQuote>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OrderLine>().HasKey(line => new { line.OrderId, line.ProductId });

        modelBuilder.Entity<Order>()
            .HasMany(order => order.Lines)
            .WithOne()
            .HasForeignKey(line => line.OrderId);

        modelBuilder.Entity<CheckoutQuoteLine>()
            .HasKey(line => new { line.QuoteId, line.ProductId });

        modelBuilder.Entity<CheckoutQuote>()
            .HasMany(quote => quote.Lines)
            .WithOne()
            .HasForeignKey(line => line.QuoteId);

        modelBuilder.Entity<Order>()
            .HasIndex(order => order.CheckoutQuoteId)
            .IsUnique();

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("OutboxMessages");

            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();

            entity.Property(x => x.Type)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(x => x.Payload)
                .IsRequired()
                .HasColumnType("text");

            entity.Property(x => x.OccurredAtUtc)
                .IsRequired();

            entity.Property(x => x.PublishedAtUtc);

            entity.Property(x => x.AttemptCount)
                .IsRequired()
                .HasDefaultValue(0);

            entity.Property(x => x.LastError)
                .HasMaxLength(2000);

            entity.Property(x => x.NextAttemptAtUtc);

            entity.HasIndex(x => new { x.PublishedAtUtc, x.NextAttemptAtUtc, x.OccurredAtUtc });
        });
    }
}