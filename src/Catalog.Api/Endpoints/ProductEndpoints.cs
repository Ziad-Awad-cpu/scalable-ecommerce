using Catalog.Api.Contracts;
using Catalog.Api.Data;
using Microsoft.EntityFrameworkCore;
namespace Catalog.Api.Endpoints;

public static class ProductEndpoints
{
    public static void MapProductEndpoints(this WebApplication app)
    {
        var productRoutes = app.MapGroup("/products");

        productRoutes.MapGet("", async (CatalogDbContext db, int? limit, int? afterId) =>
        {
            var pageSize = limit ?? 20; // Default page size is 20 if limit is not provided

            if(pageSize < 1 || pageSize > 100)
            {
                return Results.BadRequest("limit must be between 1 and 100");
            }

            var query = db.Products.AsQueryable();

            if (afterId.HasValue)
            {
                query = query.Where(p => p.Id > afterId.Value);
            }

           var products = await query
            .OrderBy(p => p.Id)
            .Select(product => new ProductResponse(product.Id, product.Name, product.Price, product.Currency))
            .Take(pageSize)
            .ToListAsync();

            return Results.Ok(products);
        });




        //Lookup product by id
        productRoutes.MapGet("/{id:int}", async (int id, CatalogDbContext db) =>
        {
            var product = await db.Products
                .Where(p => p.Id == id)
                .Select(p => new ProductResponse(p.Id, p.Name, p.Price, p.Currency))
                .FirstOrDefaultAsync();

            if (product is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(product);
        });

        productRoutes.MapPost("", async (CreateProductRequest request, CatalogDbContext db) =>
        {

            if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Currency))
            {
                return Results.BadRequest("Name and Currency cannot be blank.");
            }

            if (request.Price <= 0)
            {
                return Results.BadRequest("Price must be greater than zero.");
            }


            var product = new Product
            {
                Name = request.Name,
                Price = request.Price,
                Currency = request.Currency
            };


            db.Products.Add(product);
            await db.SaveChangesAsync();


            var response = new ProductResponse(product.Id, product.Name, product.Price, product.Currency);


            return Results.Created($"/products/{product.Id}", response);
        }).RequireAuthorization("CatalogWrite");

        productRoutes.MapPatch("/{id:int}/price", async (int id, UpdateProductPriceRequest request, CatalogDbContext db) =>
        {
            if (request.Price <= 0)
            {
                return Results.BadRequest("Price cannot be zero or negative.");

            }
            var product = await db.Products.FirstOrDefaultAsync(p => p.Id == id);

            if (product is null)
            {
                return Results.NotFound();
            }

            product.Price = request.Price;
            await db.SaveChangesAsync();

            return Results.NoContent(); // 204 No Content HTTP status code

        }).RequireAuthorization("CatalogWrite");
    }
       
}
