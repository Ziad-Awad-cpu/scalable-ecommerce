using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orders.Api.Contracts;
using Orders.Api.Data;
using Orders.Api.Services;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using System.Runtime.InteropServices;
namespace Orders.Api.Endpoints;

public static class CheckoutEndpoints
{
    public static void MapCheckoutEndpoints(this WebApplication app)
    {
        app.MapGet("/checkout/preview", async (IHttpClientFactory httpClientFactory,
            HttpContext httpContext, CancellationToken cancellationToken) =>
        {
            try
            {
                var accessToken = await httpContext.GetTokenAsync("access_token");
                
                if(string.IsNullOrWhiteSpace(accessToken))
                {
                    return Results.Unauthorized();
                }

                var cartClient = httpClientFactory.CreateClient("Cart");

                using var cartRequest = new HttpRequestMessage(HttpMethod.Get, "cart/items");

                cartRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                // connect to Cart Service
                using var cartResponse = await cartClient.SendAsync(cartRequest, cancellationToken);
                if (!cartResponse.IsSuccessStatusCode)
                {
                    return Results.StatusCode(502); // Bad Gateway — could not communicate with the cart service
                }

                var cartItems = await cartResponse.Content.ReadFromJsonAsync<List<CartItemResponse>>(
                    cancellationToken: cancellationToken);

                if (cartItems is null)
                {
                    return Results.StatusCode(502); // Bad Gateway — invalid response body from cart service
                }

                var catalogClient = httpClientFactory.CreateClient("Catalog");
                var previewLines = new List<CheckoutPreviewLineResponse>();

                foreach (var item in cartItems)
                {
                    // connect to Catalog Service
                    using var catalogResponse = await catalogClient.GetAsync($"products/{item.ProductId}", cancellationToken);

                    if (!catalogResponse.IsSuccessStatusCode)
                    {
                        return Results.StatusCode(502); // Catalog failed to provide price info
                    }
                    var product = await catalogResponse.Content.ReadFromJsonAsync<CatalogProductResponse>(
                        cancellationToken: cancellationToken);

                    if (product is null)
                    {
                        return Results.StatusCode(502);
                    }
                    previewLines.Add(new CheckoutPreviewLineResponse(

                        item.ProductId,
                        item.Quantity,
                        item.UnitPriceAtAdd,
                        product.Price,
                        product.Currency,
                        item.Quantity * product.Price
                    ));
                }

                return Results.Ok(previewLines);

            }
            catch (HttpRequestException)
            {
                return Results.StatusCode(502);
            }
        }).RequireAuthorization();


        app.MapPost("/checkout/quotes", async (IHttpClientFactory httpClientFactory,
            OrdersDbContext db,
            ClaimsPrincipal user, HttpContext httpContext, CancellationToken cancellationToken) =>
        {

            if(!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
            {
                return Results.Forbid();
            }
            try
            {
                var accessToken = await httpContext.GetTokenAsync("access_token");

                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    return Results.Unauthorized();
                }

                using var cartRequest = new HttpRequestMessage(HttpMethod.Get, "cart/items");

                cartRequest.Headers.Authorization = new System.Net.Http.Headers.
                AuthenticationHeaderValue("Bearer", accessToken);

                var cartClient = httpClientFactory.CreateClient("Cart");

                using var cartResponse = await cartClient.SendAsync(cartRequest, cancellationToken);

                if (!cartResponse.IsSuccessStatusCode)
                {
                    return Results.StatusCode(502); // Bad Getway — could not communicate with the cart service
                }
                var cartItems = await cartResponse.Content
                    .ReadFromJsonAsync<List<CartItemResponse>>(
                        cancellationToken: cancellationToken);

                if (cartItems is null)
                {
                    return Results.StatusCode(502);
                }

                if (cartItems.Count == 0)
                {
                    return Results.BadRequest("Cannot create a quote for an empty cart.");
                }

                var now = DateTimeOffset.UtcNow;

                var quote = new CheckoutQuote
                {

                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    CreatedAtUtc = now,
                    ExpiresAtUtc = now.AddMinutes(10)
                };

                var catalogClient = httpClientFactory.CreateClient("Catalog");

                foreach (var item in cartItems)
                {
                    using var catalogResponse = await catalogClient.GetAsync($"products/{item.ProductId}", cancellationToken);

                    if (!catalogResponse.IsSuccessStatusCode)
                    {
                        return Results.StatusCode(502); // Bad Getway — could not communicate with the catalog service
                    }

                    var product = await catalogResponse.Content
                        .ReadFromJsonAsync<CatalogProductResponse>(
                            cancellationToken: cancellationToken);

                    if (product is null)
                    {
                        return Results.StatusCode(502);
                    }

                    quote.Lines.Add(new CheckoutQuoteLine
                    {
                        QuoteId = quote.Id,
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = item.Quantity,
                        UnitPrice = product.Price,
                        Currency = product.Currency
                    });
                }

                db.CheckoutQuotes.Add(quote);
                await db.SaveChangesAsync(cancellationToken);

                return Results.Ok(new { quote.Id, quote.ExpiresAtUtc });
            }
            catch (HttpRequestException)
            {
                return Results.StatusCode(502);
            }

        }).RequireAuthorization();


        app.MapGet("/checkout/quotes/{quoteId:guid}", async (Guid quoteId, OrdersDbContext db, ClaimsPrincipal user) => {


            if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
            {
                return Results.Forbid();
            }

            var quote = await db.CheckoutQuotes
            .Where(q => q.Id == quoteId && q.CustomerId == customerId)
            .Select(q => new
            {
                q.Id,
                q.CreatedAtUtc,
                q.ExpiresAtUtc,
                q.Status,
                Lines = q.Lines.Select(l => new
                {
                    l.ProductId,
                    l.Quantity,
                    l.UnitPrice,
                    l.Currency
                })

            })
            .FirstOrDefaultAsync();

            if (quote is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(quote);

        }).RequireAuthorization();


        app.MapPost("/checkout/quotes/{quoteId:guid}/confirm", async (Guid quoteId, OrdersDbContext db, 
            IHttpClientFactory httpClientFactory, OrderStockService orderStockService,
            ClaimsPrincipal user, CancellationToken cancellationToken) =>
        {

            if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
            {
                return Results.Forbid();
            }

            var quote = await db.CheckoutQuotes.Include(q => q.Lines).FirstOrDefaultAsync(q => q.Id == quoteId && q.CustomerId == customerId);

            if (quote is null)
            {
                return Results.NotFound();
            }

            var existingOrder = await db.Orders.Include(o => o.Lines).FirstOrDefaultAsync(o =>
                o.CheckoutQuoteId == quote.Id && o.CustomerId == customerId);
               
            if (existingOrder is not null)
            {
                return await orderStockService.ReserveStockAsync(existingOrder, cancellationToken);
            }

            if (quote.Status != QuoteStatus.Pending)
            {
                return Results.Conflict("Quote is no longer pending.");
            }

            if (quote.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                return Results.Conflict("Quote has expired");
            }

            try
            {
                var catalogClient = httpClientFactory.CreateClient("Catalog");

                foreach (var line in quote.Lines)
                {
                    using var catalogResponse = await catalogClient.GetAsync($"products/{line.ProductId}");

                    if (catalogResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        return Results.Conflict("Product is no longer available in the catalog. Please review your checkout.");
                    }
                    if (!catalogResponse.IsSuccessStatusCode)
                    {
                        return Results.StatusCode(502); // Bad Gateway — communication failure
                    }
                    var product = await catalogResponse.Content.ReadFromJsonAsync<CatalogProductResponse>();

                    if (product is null)
                    {
                        return Results.StatusCode(502);
                    }
                    if (product.Price != line.UnitPrice || product.Currency != line.Currency)
                    {
                        return Results.Conflict("Product prices or currency have changed. Please review your checkout.");
                    }
                }
            }
            catch (HttpRequestException)
            {
                return Results.StatusCode(502);
            }
            catch (OperationCanceledException)
            {
                return Results.StatusCode(504); // Catalog request timeout
            }

            if (quote.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                return Results.Conflict("Quote has expired");
            }
            await using var transaction = await db.Database.BeginTransactionAsync();

            var claimedQuotes = await db.Database.ExecuteSqlInterpolatedAsync($""" 
                UPDATE "CheckoutQuotes"
                SET "Status"  = {(int)QuoteStatus.Accepted}
                WHERE "Id" = {quoteId}
                AND "CustomerId" = {customerId}
                AND "Status" = {(int)QuoteStatus.Pending}
                AND "ExpiresAtUtc" > clock_timestamp();

            """);

            if (claimedQuotes == 0)
            {
                await transaction.RollbackAsync();

                var savedOrder = await db.Orders.Include(o => o.Lines)
                .SingleOrDefaultAsync(o => o.CheckoutQuoteId == quoteId && o.CustomerId == customerId);

                if (savedOrder is not null)
                {
                    return await orderStockService.ReserveStockAsync(savedOrder, cancellationToken);
                }

                return Results.Conflict("Quote has expired or is no longer pending.");
            }
            var order = new Order
            {
                Id = Guid.NewGuid(),
                CustomerId = quote.CustomerId,
                CheckoutQuoteId = quote.Id,
                CreatedAtUtc = DateTimeOffset.UtcNow

            };

            foreach (var quoteLine in quote.Lines)
            {
                order.Lines.Add(new OrderLine
                {
                    OrderId = order.Id,
                    ProductId = quoteLine.ProductId,
                    ProductName = quoteLine.ProductName,
                    Quantity = quoteLine.Quantity,
                    UnitPrice = quoteLine.UnitPrice,
                    Currency = quoteLine.Currency
                });
            }
            db.Orders.Add(order);

            try
            {
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException

            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "IX_Orders_CheckoutQuoteId"
            })
            {
                await transaction.RollbackAsync();
                db.ChangeTracker.Clear();

                var savedOrder = await db.Orders.Include(o => o.Lines).SingleAsync(o =>
                    o.CheckoutQuoteId == quoteId && o.CustomerId == customerId);

                return await orderStockService.ReserveStockAsync(savedOrder, cancellationToken); 
            }

            return await orderStockService.ReserveStockAsync(order, cancellationToken);
        }).RequireAuthorization(); ;


    }
}