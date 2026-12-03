using Microsoft.EntityFrameworkCore;

namespace Payments.Api.Data;

public sealed class PaymentsDbContext(DbContextOptions <PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();

    public DbSet<SimulatedCharge> SimulatedCharges => Set<SimulatedCharge>();

    public DbSet<OrderPaymentGate> OrderPaymentGates => Set<OrderPaymentGate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PaymentAttempt>(entity =>
        {
            entity.ToTable("PaymentAttempts", table =>
            {
                table.HasCheckConstraint("CK_PaymentAttempts_Amount_Positive", "\"Amount\" > 0");
        });
            entity.Property(attempt => attempt.Amount)
                .HasPrecision(18, 2);

            entity.Property(attempt => attempt.Currency)
                .HasMaxLength(3);

            entity.HasIndex(attempt => attempt.OrderId)
                .IsUnique()
                .HasFilter("\"Status\" IN (0, 1)");
        });

        modelBuilder.Entity<SimulatedCharge>(entity => {
            entity.ToTable("SimulatedCharges");
            entity.HasKey(charge => charge.AttemptId);
            entity.Property(charge => charge.Amount).HasPrecision(18, 2);
            entity.Property(charge => charge.Currency).HasMaxLength(3);
            entity.ToTable(table =>
            table.HasCheckConstraint("CK_SimulatedCharges_Amount_Positive", "\"Amount\" > 0"));
        });

        modelBuilder.Entity<OrderPaymentGate>(entity =>
        {
            entity.ToTable("OrderPaymentGates");
            entity.HasKey(gate => gate.OrderId);
            entity.Property(gate => gate.OrderId).ValueGeneratedNever();
        });
    }
}