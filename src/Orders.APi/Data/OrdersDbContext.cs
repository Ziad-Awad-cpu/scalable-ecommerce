using Microsoft.EntityFrameworkCore;

namespace Orders.Api.Data;

public sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderLine> OrderLines => Set<OrderLine>();

    public DbSet<CheckoutQuote> CheckoutQuotes => Set<CheckoutQuote>();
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
    }
}