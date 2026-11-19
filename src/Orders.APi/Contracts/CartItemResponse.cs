namespace Orders.Api.Contracts;

record CartItemResponse(int ProductId, 
    int Quantity,
    string ProductNameAtAdd,
    decimal UnitPriceAtAdd,
    string CurrencyAtAdd
 );


record CatalogProductResponse(int Id, string Name, decimal Price, string Currency);