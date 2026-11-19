namespace Orders.Api.Contracts;


record CheckoutPreviewLineResponse(
    int ProductId,
    int Quantity,
    decimal UnitPriceAtAdd,
    decimal CurrentUnitPrice,
    string Currency,
    decimal LineSubtotal
 );