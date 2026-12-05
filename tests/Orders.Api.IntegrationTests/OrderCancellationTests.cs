using Ecommerce.Contracts.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Orders.Api.Data;
using Org.BouncyCastle.Asn1.X509;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Testcontainers.PostgreSql;
using Xunit;

namespace Orders.Api.IntegrationTests;

public sealed class OrderCancellationTests
{
    [Fact]
    public async Task CancelOrder_AsAnotherCustomer_ReturnsNotFoundWithoutCallingDependencies()
    {
        await using var database =
            new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var customerB = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerA,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer", CreateCustomerToken(customerB));

        using var response = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        Assert.Equal(0, factory.PaymentsHandler.RequestCount);
        Assert.Equal(0, factory.InventoryHandler.RequestCount);

        await using var verifyScope =
            factory.Services.CreateAsyncScope();

        var verifyDb = verifyScope.ServiceProvider
            .GetRequiredService<OrdersDbContext>();

        var savedOrder = await verifyDb.Orders
            .AsNoTracking()
            .SingleAsync(o => o.Id == orderId);

        Assert.Equal(customerA, savedOrder.CustomerId);
        Assert.Equal(OrderStatus.Confirmed, savedOrder.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, OrderPaymentStatus.Paid)]
    [InlineData(OrderStatus.Rejected, OrderPaymentStatus.Unpaid)]
    [InlineData(OrderStatus.PendingStock, OrderPaymentStatus.Unpaid)]
    public async Task CancelOrder_WhenNotEligible_ReturnsConflictWithoutCallingDependencies(
    OrderStatus status,
    OrderPaymentStatus paymentStatus)
    {
        await using var database =
            new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = status,
                PaymentStatus = paymentStatus
            });

            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer", CreateCustomerToken(customerId));

        using var response = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, factory.PaymentsHandler.RequestCount);
        Assert.Equal(0, factory.InventoryHandler.RequestCount);

        await using var verifyScope = factory.Services.CreateAsyncScope();

        var verifyDb = verifyScope.ServiceProvider
            .GetRequiredService<OrdersDbContext>();

        var savedOrder = await verifyDb.Orders
            .AsNoTracking()
            .SingleAsync(o => o.Id == orderId);

        Assert.Equal(status, savedOrder.Status);
        Assert.Equal(paymentStatus, savedOrder.PaymentStatus);
    }

    [Fact]
    public async Task CancelOrder_WhenAlreadyCancelled_ReturnsOkWithoutCallingDependencies()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using(var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Cancelled,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue(
                "Bearer", CreateCustomerToken(customerId));

        using var response = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, body.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            body.GetProperty("status").GetInt32());

        Assert.Equal(0, factory.PaymentsHandler.RequestCount);
        Assert.Equal(0, factory.InventoryHandler.RequestCount);

        await using var verifyScope =
            factory.Services.CreateAsyncScope();

        var verifyDb = verifyScope.ServiceProvider
            .GetRequiredService<OrdersDbContext>();

        var savedOrder = await verifyDb.Orders
            .AsNoTracking()
            .SingleAsync(o => o.Id == orderId);

        Assert.Equal(customerId, savedOrder.CustomerId);
        Assert.Equal(OrderStatus.Cancelled, savedOrder.Status);
    }

    [Fact]
    public async Task CancelOrder_WhenPaymentsReportsSucceeded_ReturnsConflictWithoutReleasingStock()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

            factory.PaymentsHandler.Responder = (request, cancellationToken) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"/internal/orders/{orderId}/payment-gate/close", request.RequestUri?.AbsolutePath);

                var response = new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = JsonContent.Create(new
                    {
                        orderId,
                        reason = "PaymentSucceeded"
                    })
                };

                return Task.FromResult(response);
            };
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new
                AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

            using var response = await client.PostAsync($"/orders/{orderId}/cancel", content: null);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("PaymentSucceeded", body.GetProperty("reason").GetString());

            Assert.Equal(1, factory.PaymentsHandler.RequestCount);
            Assert.Equal(0, factory.InventoryHandler.RequestCount);

            await using var verifyScope = factory.Services.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders.AsNoTracking()
                .SingleAsync(o => o.Id == orderId);


            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.Confirmed, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
        }

    [Fact]
    public async Task CancelOrder_WhenPaymentsReportsPending_ReturnsAcceptedWithoutReleasingStock()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();

            factory.PaymentsHandler.Responder = (request, cancellationToken) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"/internal/orders/{orderId}/payment-gate/close", request.RequestUri?.AbsolutePath);

                var response = new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = JsonContent.Create(new
                    {
                        orderId,
                        reason = "PaymentPending"
                    })
                };

                return Task.FromResult(response);
            };

            using var client = factory.CreateClient();

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

            using var response = await client.PostAsync(
                $"/orders/{orderId}/cancel", content: null);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("PaymentPending", body.GetProperty("reason").GetString());

            Assert.Equal(1, factory.PaymentsHandler.RequestCount);
            Assert.Equal(0, factory.InventoryHandler.RequestCount);

            await using var verifyScope = factory.Services.CreateAsyncScope();

            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.PendingCancellation, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
        }
    }

    [Fact]
    public async Task CancelOrder_WhenGateClosesAndStockReleases_ReturnsCancelled()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        factory.PaymentsHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/internal/orders/{orderId}/payment-gate/close",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    orderId,
                    isClosed = true
                })
            };

            return Task.FromResult(response);
        };

        factory.InventoryHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);
            Assert.Equal(1, factory.PaymentsHandler.RequestCount);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    reservationId,
                    status = "Released"
                })
            };

            return Task.FromResult(response);
        };

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var firstResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        var firstBody = await firstResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, firstBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            firstBody.GetProperty("status").GetInt32());

        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);

        await using (var verifyScope = factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.Cancelled, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
        }

        // Repeat cancellation to verify idempotency without extra downstream calls.
        using var retryResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var retryBody = await retryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, retryBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            retryBody.GetProperty("status").GetInt32());

        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);
    }

    [Fact]
    public async Task CancelOrder_WhenInventoryFailsThenRetrySucceeds_RecoversToCancelled()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        factory.PaymentsHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/internal/orders/{orderId}/payment-gate/close",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    orderId,
                    isClosed = true
                })
            };

            return Task.FromResult(response);
        };

        factory.InventoryHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var firstResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.BadGateway, firstResponse.StatusCode);
        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);

        await using (var verifyScope = factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.PendingCancellation, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
        }

        // Switch Inventory to succeed on retry and re-send cancellation.
        factory.InventoryHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    reservationId,
                    status = "Released"
                })
            };

            return Task.FromResult(response);
        };

        using var retryResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var retryBody = await retryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, retryBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            retryBody.GetProperty("status").GetInt32());

        Assert.Equal(2, factory.PaymentsHandler.RequestCount);
        Assert.Equal(2, factory.InventoryHandler.RequestCount);

        await using (var finalScope = factory.Services.CreateAsyncScope())
        {
            var finalDb = finalScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var finalOrder = await finalDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, finalOrder.CustomerId);
            Assert.Equal(OrderStatus.Cancelled, finalOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, finalOrder.PaymentStatus);
        }
    }

    [Fact]
    public async Task CancelOrder_WhenPaymentsIsUnavailable_ReturnsBadGatewayWithoutReleasingStock()
    {
        // Spin up an isolated PostgreSQL container and test host for this scenario.
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        // Seed a Confirmed, Unpaid order owned by the requesting customer.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        // Simulate Payments being unavailable (503) when closing the payment gate.
        factory.PaymentsHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/internal/orders/{orderId}/payment-gate/close",
                request.RequestUri?.AbsolutePath);

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };

        // Leave InventoryHandler.Responder unset so any unexpected release call throws immediately.
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var response = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        // Orders translates an unexpected/unavailable Payments response into 502 Bad Gateway.
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        // Payments was attempted once; Inventory was never contacted.
        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(0, factory.InventoryHandler.RequestCount);

        // Verify the order stays in PendingCancellation / Unpaid so it can be retried later.
        await using var verifyScope = factory.Services.CreateAsyncScope();

        var verifyDb = verifyScope.ServiceProvider
            .GetRequiredService<OrdersDbContext>();

        var savedOrder = await verifyDb.Orders
            .AsNoTracking()
            .SingleAsync(o => o.Id == orderId);

        Assert.Equal(customerId, savedOrder.CustomerId);
        Assert.Equal(OrderStatus.PendingCancellation, savedOrder.Status);
        Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);
    }

    [Fact]
    public async Task CancelOrder_WhenGateClosesAndStockReleases_CancelsOrderAndWritesOutboxMessage()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        factory.PaymentsHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/internal/orders/{orderId}/payment-gate/close",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    orderId,
                    isClosed = true
                })
            };

            return Task.FromResult(response);
        };

        factory.InventoryHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);
            Assert.Equal(1, factory.PaymentsHandler.RequestCount);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    reservationId,
                    status = "Released"
                })
            };

            return Task.FromResult(response);
        };

        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var firstResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        var firstBody = await firstResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, firstBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            firstBody.GetProperty("status").GetInt32());

        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);

        await using (var verifyScope = factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.Cancelled, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);

            var outboxMessages = await verifyDb.OutboxMessages
                .AsNoTracking()
                .ToListAsync();

            Assert.Single(outboxMessages);

            var outbox = outboxMessages[0];
            Assert.Equal("orders.order-cancelled.v1", outbox.Type);
            Assert.Null(outbox.PublishedAtUtc);

            var cancelledEvent = JsonSerializer.Deserialize<OrderCancelled>(outbox.Payload);
            Assert.NotNull(cancelledEvent);
            Assert.Equal(orderId, cancelledEvent.OrderId);
            Assert.Equal(customerId, cancelledEvent.CustomerId);
            Assert.Equal(outbox.Id, cancelledEvent.EventId);
            Assert.Equal(outbox.OccurredAtUtc, cancelledEvent.CancelledAtUtc);
        }

        // Repeat cancellation to verify idempotency without extra downstream calls or duplicate outbox rows.
        using var retryResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var retryBody = await retryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, retryBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            retryBody.GetProperty("status").GetInt32());

        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);

        await using (var afterRetryScope = factory.Services.CreateAsyncScope())
        {
            var afterRetryDb = afterRetryScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var outboxCountAfterRetry = await afterRetryDb.OutboxMessages
                .AsNoTracking()
                .CountAsync();

            Assert.Equal(1, outboxCountAfterRetry);
        }
    }

    [Fact]
    public async Task CancelOrder_WhenStockReleaseFailsThenRetrySucceeds_CancelsAndWritesOutbox()
    {
        // Spin up an isolated PostgreSQL container and test host for this scenario.
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory =
            new OrdersApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var reservationId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            await db.Database.MigrateAsync();

            db.Orders.Add(new Order
            {
                Id = orderId,
                CustomerId = customerId,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Status = OrderStatus.Confirmed,
                PaymentStatus = OrderPaymentStatus.Unpaid
            });

            await db.SaveChangesAsync();
        }

        factory.PaymentsHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/internal/orders/{orderId}/payment-gate/close",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    orderId,
                    isClosed = true
                })
            };

            return Task.FromResult(response);
        };

        factory.InventoryHandler.Responder = (request, cancellationToken) => {

            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        };

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var firstResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.BadGateway, firstResponse.StatusCode);
        Assert.Equal(1, factory.PaymentsHandler.RequestCount);
        Assert.Equal(1, factory.InventoryHandler.RequestCount);

        // Verify order remains PendingCancellation and no outbox message exists after the failed attempt.
        await using (var verifyScope = factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var savedOrder = await verifyDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, savedOrder.CustomerId);
            Assert.Equal(OrderStatus.PendingCancellation, savedOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, savedOrder.PaymentStatus);

            var outboxCountAfterFailure = await verifyDb.OutboxMessages
                .AsNoTracking()
                .CountAsync();

            Assert.Equal(0, outboxCountAfterFailure);
        }

        // Switch Inventory to succeed on retry and re-send cancellation.
        factory.InventoryHandler.Responder = (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(
                $"/stock/reservations/by-order/{orderId}/release",
                request.RequestUri?.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    reservationId,
                    status = "Released"
                })
            };

            return Task.FromResult(response);
        };

        using var retryResponse = await client.PostAsync(
            $"/orders/{orderId}/cancel", content: null);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var retryBody = await retryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, retryBody.GetProperty("orderId").GetGuid());
        Assert.Equal(
            (int)OrderStatus.Cancelled,
            retryBody.GetProperty("status").GetInt32());

        Assert.Equal(2, factory.PaymentsHandler.RequestCount);
        Assert.Equal(2, factory.InventoryHandler.RequestCount);

        // Verify final Cancelled state and a single outbox row after recovery.
        await using (var finalScope = factory.Services.CreateAsyncScope())
        {
            var finalDb = finalScope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            var finalOrder = await finalDb.Orders
                .AsNoTracking()
                .SingleAsync(o => o.Id == orderId);

            Assert.Equal(customerId, finalOrder.CustomerId);
            Assert.Equal(OrderStatus.Cancelled, finalOrder.Status);
            Assert.Equal(OrderPaymentStatus.Unpaid, finalOrder.PaymentStatus);

            var outboxCountAfterSuccess = await finalDb.OutboxMessages
                .AsNoTracking()
                .CountAsync();

            Assert.Equal(1, outboxCountAfterSuccess);
        }
    }
    private static string CreateCustomerToken(Guid customerId)
    {
        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: OrdersApiFactory.TestIssuer,
            audience: OrdersApiFactory.TestAudience,
            claims:
            [
                new Claim("sub", customerId.ToString())
            ],
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                OrdersApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}