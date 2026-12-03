namespace Orders.Api.Data;

public enum OrderStatus
{
    Confirmed = 1,
    Rejected = 2,
    PendingStock = 0,
    PendingCancellation = 3,
    Cancelled = 4
}