using Microsoft.EntityFrameworkCore;

namespace Inventory.Api.Data;

public sealed class InventoryDbContext(
    DbContextOptions<InventoryDbContext> options) : DbContext(options)
{
    public DbSet<StockItem> StockItems => Set<StockItem>();

    public DbSet<StockReservation> StockReservations =>
    Set<StockReservation>();

    public DbSet<StockReservationLine> StockReservationLines =>
        Set<StockReservationLine>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var stockItem = modelBuilder.Entity<StockItem>();

        stockItem.HasKey(item => item.ProductId);

        stockItem.Property(item => item.ProductId)
            .ValueGeneratedNever();

        stockItem.ToTable("StockItems", table =>
        {
            table.HasCheckConstraint(
                "CK_StockItems_OnHandNonNegative",
                "\"OnHandQuantity\" >= 0");

            table.HasCheckConstraint(
                "CK_StockItems_ReservedNonNegative",
                "\"ReservedQuantity\" >= 0");

            table.HasCheckConstraint(
                "CK_StockItems_ReservedWithinOnHand",
                "\"ReservedQuantity\" <= \"OnHandQuantity\"");
        });

        modelBuilder.Entity<StockReservation>()
            .HasIndex(reservation => reservation.OrderId)
            .IsUnique();

        modelBuilder.Entity<StockReservation>()
            .HasMany(reservation => reservation.Lines)
            .WithOne()
            .HasForeignKey(line => line.ReservationId);

        modelBuilder.Entity<StockReservationLine>()
            .HasKey(line => new { line.ReservationId, line.ProductId });

        modelBuilder.Entity<StockReservationLine>()
            .ToTable("StockReservationLines", table =>
            {
                table.HasCheckConstraint(
                    "CK_StockReservationLines_QuantityPositive",
                    "\"Quantity\" > 0");
            });


    }
}