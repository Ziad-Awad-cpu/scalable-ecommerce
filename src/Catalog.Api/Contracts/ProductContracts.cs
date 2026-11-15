namespace Catalog.Api.Contracts;

record ProductResponse(int Id, string Name, decimal Price, string Currency);
record CreateProductRequest(string Name, decimal Price, string Currency);
record UpdateProductPriceRequest(decimal Price);