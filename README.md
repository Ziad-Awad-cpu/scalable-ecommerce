## View a cancellation trace locally

Start Jaeger from the repository root.

```powershell
docker compose up -d jaeger
```

1. Run Orders, Payments, Inventory, and Notifications in `Development`.
2. In Postman, cancel a confirmed, unpaid order.
3. Open [Jaeger](http://localhost:16686), select `orders-api` under **Service**, and click **Find Traces**.
4. Open the latest `POST /orders/{orderId}/cancel` trace. After Notifications processes the event, refresh the trace to see `outbox.publish`, `order-cancelled.consume`, and `notification.process`. A successful delivery is tagged `notification.outcome = sent`.

### Keycloak setup for Notifications

In the `ecommerce` realm, open **Clients → notifications-service**.

- Under **Client scopes**, add `kc-admin-api` as a **Default** scope so the service token is issued for the Keycloak Admin API.
- Under **Service account roles**, assign `view-users` from the `realm-management` client so Notifications can look up the customer's verified email address.

Restart Notifications.Worker after changing these settings so it requests a fresh token.

## Run the API gateway locally

Start Catalog on port `5080` and Orders on port `5082`. From the repository root, start the gateway in Development:

```powershell
dotnet run --project src/Gateway.Api --no-launch-profile -- --environment Development --urls http://localhost:5090
```

Use `http://localhost:5090` as the base URL in Postman.

| Method | Path | Authentication |
|---|---|---|
| `GET` | `/products` | Public |
| `GET` | `/orders/{orderId}` | Bearer token for the order owner |
| `POST` | `/orders/{orderId}/cancel` | Bearer token for the order owner |

To test cancellation, use the ID of a confirmed, unpaid order.