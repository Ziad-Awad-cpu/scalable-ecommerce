using Cart.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Testcontainers.PostgreSql;
using Xunit;
namespace Cart.Api.IntegrationTests;

public sealed class CartOwnershipTests
{
    [Fact]
    public async Task CustomerB_CannotReadOrDeleteCustomerAsCartItem()
    {
        await using var database = new PostgreSqlBuilder("postgres:17")
            .Build();

        await database.StartAsync();

        await using var factory =
            new CartApiFactory(database.GetConnectionString());

        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<CartDbContext>();

            await db.Database.MigrateAsync();

            // Add customer-a's cart item here, then save it.
            db.CartItems.Add(new CartItem
            {
                CartId = customerA,
                ProductId = 2,
                Quantity = 1,
                ProductNameAtAdd = "Xbox",
                UnitPriceAtAdd = 1100m,
                CurrencyAtAdd = "EGP"
            });
            
            await db.SaveChangesAsync();
           
        }

        using var clientA = factory.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(customerA));

        using var clientB = factory.CreateClient();
        clientB.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(customerB));

        // GET / cart / items as customer B-> 200 OK and empty array[]
        using var getAsBResponse = await clientB.GetAsync("/cart/items");
        Assert.Equal(HttpStatusCode.OK, getAsBResponse.StatusCode);

        var itemsAsB = await getAsBResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, itemsAsB.ValueKind);
        Assert.Equal(0, itemsAsB.GetArrayLength());
        
        // DELETE /cart/items/2 as customer B -> 404 NotFound
        using var deleteAsBResponse = await clientB.DeleteAsync("/cart/items/2");
        Assert.Equal(HttpStatusCode.NotFound, deleteAsBResponse.StatusCode);

        // 3. GET /cart/items as customer A -> 200 OK, 1 item (productId = 2, quantity = 1)
        using var getAsAResponse = await clientA.GetAsync("/cart/items");
        Assert.Equal(HttpStatusCode.OK, getAsAResponse.StatusCode);

        var itemsAsA = await getAsAResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, itemsAsA.ValueKind);
        Assert.Equal(1, itemsAsA.GetArrayLength());
        Assert.Equal(2, itemsAsA[0].GetProperty("productId").GetInt32());
        Assert.Equal(1, itemsAsA[0].GetProperty("quantity").GetInt32());

        // DELETE /cart/items/2 as customer A -> 204 NoContent
        using var deleteAsAResponse = await clientA.DeleteAsync("/cart/items/2");
        Assert.Equal(HttpStatusCode.NoContent, deleteAsAResponse.StatusCode);

        // 5. GET /cart/items as customer A -> 200 OK and empty array []
        using var finalGetAsAResponse = await clientA.GetAsync("/cart/items");
        Assert.Equal(HttpStatusCode.OK, finalGetAsAResponse.StatusCode);

        var finalItemsAsA = await finalGetAsAResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, finalItemsAsA.ValueKind);
        Assert.Equal(0, finalItemsAsA.GetArrayLength());
    }

    [Fact]
    public async Task AddSameProduct_ForDifferentCustomers_KeepsQuantitiesSeparate()
    {
        await using var database = new PostgreSqlBuilder("postgres:17")
            .Build();

        await database.StartAsync();

        await using var factory =
            new CartApiFactory(database.GetConnectionString());

        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<CartDbContext>();

            await db.Database.MigrateAsync();

        }

        using var clientA = factory.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(customerA));

        using var clientB = factory.CreateClient();
        clientB.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(customerB));

        // 1. A posts product 2, quantity 2 -> 200 OK
        using var postA1 = await clientA.PostAsJsonAsync(
            "/cart/items",
            new { productId = 2, quantity = 2 });
        Assert.Equal(HttpStatusCode.OK, postA1.StatusCode);

        // 2. B posts product 2, quantity 5 -> 200 OK
        using var postB1 = await clientB.PostAsJsonAsync(
            "/cart/items",
            new { productId = 2, quantity = 5 });
        Assert.Equal(HttpStatusCode.OK, postB1.StatusCode);

        // 3. A posts product 2, quantity 1 again -> 200 OK (total for A becomes 3)
        using var postA2 = await clientA.PostAsJsonAsync(
            "/cart/items",
            new { productId = 2, quantity = 1 });
        Assert.Equal(HttpStatusCode.OK, postA2.StatusCode);

        // 4. GET A's cart -> 200 OK, 1 item, productId = 2, quantity = 3
        using var getA = await clientA.GetAsync("/cart/items");
        Assert.Equal(HttpStatusCode.OK, getA.StatusCode);

        var itemsA = await getA.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, itemsA.ValueKind);
        Assert.Equal(1, itemsA.GetArrayLength());
        Assert.Equal(2, itemsA[0].GetProperty("productId").GetInt32());
        Assert.Equal(3, itemsA[0].GetProperty("quantity").GetInt32());

        // 5. GET B's cart -> 200 OK, 1 item, productId = 2, quantity = 5
        using var getB = await clientB.GetAsync("/cart/items");
        Assert.Equal(HttpStatusCode.OK, getB.StatusCode);

        var itemsB = await getB.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, itemsB.ValueKind);
        Assert.Equal(1, itemsB.GetArrayLength());
        Assert.Equal(2, itemsB[0].GetProperty("productId").GetInt32());
        Assert.Equal(5, itemsB[0].GetProperty("quantity").GetInt32());
    }

    public static string CreateToken(Guid customerId)
    {
        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: CartApiFactory.TestIssuer,
            audience: CartApiFactory.TestAudience,
            claims: [new Claim("sub", customerId.ToString())],
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                CartApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}