using Inventory.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Api.Services;

public sealed class ReservationReleaseService(InventoryDbContext db)
{
    public async Task<IResult> ReleaseAsync(
        Guid reservationId,
        CancellationToken cancellationToken)
    {
        var reservation = await db.StockReservations
            .AsNoTracking()
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.Id == reservationId, cancellationToken);

        if (reservation is null)
        {
            return Results.NotFound();
        }

        if (reservation.Status == ReservationStatus.Released)
        {
            return Results.Ok(new
            {
                reservationId = reservation.Id,
                status = "Released"
            });
        }

        await using var transaction =
            await db.Database.BeginTransactionAsync(cancellationToken);

        var claimedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "StockReservations"
            SET "Status" = {(int)ReservationStatus.Released}
            WHERE "Id" = {reservationId}
              AND "Status" = {(int)ReservationStatus.Active}
            """, cancellationToken);

        if (claimedRows == 0)
        {
            await transaction.RollbackAsync(cancellationToken);

            var currentStatus = await db.StockReservations
                .AsNoTracking()
                .Where(r => r.Id == reservationId)
                .Select(r => (ReservationStatus?)r.Status)
                .SingleOrDefaultAsync(cancellationToken);

            if (currentStatus == ReservationStatus.Released)
            {
                return Results.Ok(new
                {
                    reservationId,
                    status = "Released"
                });
            }

            return Results.Conflict(new
            {
                reservationId,
                status = currentStatus?.ToString() ?? "Unknown",
                message = "Reservation could not be released because its state changed concurrently."
            });
        }

        foreach (var line in reservation.Lines.OrderBy(line => line.ProductId))
        {
            var updatedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "StockItems"
                SET "ReservedQuantity" = "ReservedQuantity" - {line.Quantity}
                WHERE "ProductId" = {line.ProductId}
                  AND "ReservedQuantity" >= {line.Quantity}
                """, cancellationToken);

            if (updatedRows != 1)
            {
                await transaction.RollbackAsync(cancellationToken);

                return Results.Conflict(
                    "Stock quantities are inconsistent. Reservation was not released.");
            }
        }

        await transaction.CommitAsync(cancellationToken);

        return Results.Ok(new
        {
            reservationId,
            status = "Released"
        });
    }
}