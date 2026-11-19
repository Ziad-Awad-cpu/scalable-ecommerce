using Microsoft.EntityFrameworkCore;

namespace Cart.Api.Data;

public sealed class CartDbContext(DbContextOptions<CartDbContext> options)
    : DbContext(options)
{
    public DbSet<CartItem> CartItems => Set<CartItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CartItem>()
            .HasKey(item => new { item.CartId, item.ProductId });
    }
}