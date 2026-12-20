# Scalable Ecommerce

A .NET ecommerce backend with a YARP API gateway, PostgreSQL, Keycloak, RabbitMQ, and a Notifications worker. The local demo uses Postman for API requests and Mailpit for email.

## Run the checkout and cancellation demo locally

You need Docker Compose, the .NET 10 SDK, `dotnet ef`, PowerShell, and Postman. Run the commands from the repository root.

### Start the demo infrastructure

If `.env` does not exist, copy `.env.example` to `.env` and fill in the local Keycloak client secrets and RabbitMQ credentials. Keep `.env` out of Git.

The demo uses a Compose project named `ecommerce-demo` with its own database volumes. The demo and regular stack use the same host ports. If the regular stack is running, stop it first with `docker compose --profile staging stop`. If you started it with `-p`, pass the same project name when stopping it.

```powershell
docker compose -p ecommerce-demo --profile staging up -d `
  catalog-db cart-db orders-db inventory-db payments-db notifications-db `
  keycloak rabbitmq mailpit
```

### Apply migrations and seed stock

Wait for PostgreSQL to start. Run the following in a fresh PowerShell window. It reads the demo connection strings from Compose without printing them and uses the database ports published on the Windows host.

dotnet tool restore --tool-manifest .\dotnet-tools.json
dotnet restore .\ScalableEcommerce.slnx

```powershell
$demoConfigJson = docker compose -p ecommerce-demo --profile staging config --format json
if ($LASTEXITCODE -ne 0) {
    throw 'Could not read the demo Compose configuration.'
}

$demoConfig = $demoConfigJson | ConvertFrom-Json -ErrorAction Stop
$databases = @('Catalog', 'Cart', 'Orders', 'Inventory', 'Payments', 'Notifications')
$previousConnections = @{}

try {
    foreach ($database in $databases) {
        $prefix = $database.ToLowerInvariant()
        $appService = if ($database -eq 'Notifications') {
            'notifications-worker'
        } else {
            "$prefix-api"
        }
        $key = "ConnectionStrings__$database"

        $binding = docker compose -p ecommerce-demo port "$prefix-db" 5432
        if ($LASTEXITCODE -ne 0 -or $binding -notmatch ':(\d+)$') {
            throw "Could not find the host port for $prefix-db."
        }
        $port = $Matches[1]

        $connection = $demoConfig.services.$appService.environment.$key
        if ($connection -notmatch '^Host=[^;]+;Port=\d+;') {
            throw "Missing or unexpected connection string for $appService."
        }

        $previousConnections[$key] = [Environment]::GetEnvironmentVariable($key)
        $hostConnection = $connection -replace '^Host=[^;]+;Port=\d+;', "Host=127.0.0.1;Port=$port;"
        [Environment]::SetEnvironmentVariable($key, $hostConnection)
    }

    .\scripts\Apply-Migrations.ps1 -Database $databases
    .\scripts\Seed-FreshDemo.ps1 -ComposeProject ecommerce-demo
}
finally {
    foreach ($key in $previousConnections.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previousConnections[$key])
    }
    Remove-Variable demoConfigJson, demoConfig, connection, hostConnection, previousConnections `
        -ErrorAction SilentlyContinue
}
```

On a fresh run, the seed script creates **Demo Checkout Product** priced at **100 EGP** and adds five units of stock.

### Start the APIs and worker

```powershell
$env:MAILPIT_BASE_URL = 'http://mailpit:8025/'
docker compose -p ecommerce-demo --profile staging up -d --build `
  gateway-api inventory-api notifications-worker mailpit
```

Once the APIs are listening, check the catalog and save the demo product ID.

```powershell
curl.exe -i http://localhost:15090/products
```

The first demo product is usually `1`. Check its stock through Inventory, substituting the actual ID if needed. A fresh run should show five available units.

```powershell
curl.exe -i http://localhost:15083/stock/1
```

### Create and verify a demo customer

1. Open the [Keycloak Admin Console](http://localhost:8080/admin/) and sign in as `admin` using the local Compose admin password.
2. Switch to the `ecommerce` realm and go to **Users → Add user**. Create `demo-customer` with email `demo-customer@example.test` and first and last names `Demo` and `Customer`. Leave **Email verified** off and select **Verify Email** under **Required user actions**.
3. Open the user’s **Credentials** tab, set a password, and turn **Temporary** off.
4. Sign in as `demo-customer` in the [customer account console](http://localhost:8080/realms/ecommerce/account/). Open [Mailpit](http://localhost:8025) and follow the newest verification link for `demo-customer@example.test`. Confirm that **Email verified** shows **On** in the admin console.

### Get an access token in Postman

In Postman, choose **OAuth 2.0** and configure a new token.

| Setting | Value |
|---|---|
| Grant type | Authorization Code (With PKCE) |
| Authorize using browser | On |
| Callback URL | `https://oauth.pstmn.io/v1/browser-callback` |
| Auth URL | `http://localhost:8080/realms/ecommerce/protocol/openid-connect/auth` |
| Access Token URL | `http://localhost:8080/realms/ecommerce/protocol/openid-connect/token` |
| Client ID | `ecommerce-postman` |
| Client secret | Leave blank |
| Code challenge method | SHA-256 (`S256`) |

Click **Get New Access Token**, sign in as `demo-customer`, then click **Use Token**.

### Place and cancel an unpaid order

Send these requests through `http://localhost:15090` using the customer access token.

| Request | What to send or save |
|---|---|
| `POST /cart/items` | JSON body `{"productId":1,"quantity":1}`. Use the product ID returned by Catalog. |
| `POST /checkout/quotes` | Empty body. Save the response `id` as the quote ID. |
| `POST /checkout/quotes/{quoteId}/confirm` | Empty body. Use the quote ID. Expect `200 OK` with `status: 1`. Save `orderId`. |
| `POST /orders/{orderId}/cancel` | Empty body. Use the order ID from confirmation and keep the order unpaid. |

[Mailpit](http://localhost:8025) should receive an `Order <orderId> Cancelled` email for `demo-customer@example.test`. Check the stock endpoint again to verify that Inventory released the reserved unit.

### Troubleshoot the demo

- If Docker reports that a port is already allocated, check which stack owns it with `docker ps`. Stop that stack before retrying the demo.
- If `demo-customer` cannot sign in, check that `ecommerce-demo-keycloak-1` owns port `8080`. Each Compose project has its own Keycloak database. Use `admin` for the admin console and `demo-customer` for the customer account and Postman.
- If the order stays at `status: 0` (`PendingStock`), check `GET http://localhost:15083/stock/{productId}`. Once Inventory responds successfully, retry confirmation with the **same quote ID** to resume the existing order.

To stop the demo and keep its data, run:

```powershell
docker compose -p ecommerce-demo --profile staging stop
```

## View a cancellation trace locally

Start Jaeger from the repository root.

```powershell
docker compose up -d jaeger
```

1. Run Orders, Payments, Inventory, and Notifications in `Development`.
2. In Postman, cancel a confirmed, unpaid order.
3. Open [Jaeger](http://localhost:16686), select `orders-api` under **Service**, and click **Find Traces**.
4. Open the latest `POST /orders/{orderId}/cancel` trace. After Notifications processes the event, refresh the trace to see `outbox.publish`, `order-cancelled.consume`, and `notification.process`. A successful delivery is tagged `notification.outcome = sent`.

### Keycloak setup for existing realms

A fresh import of the checked-in realm configures `notifications-service` automatically. If you are using an existing realm that predates this setup, open **Clients → notifications-service** in the `ecommerce` realm.

- Under **Client scopes**, add `kc-admin-api` as a **Default** scope so the service token is issued for the Keycloak Admin API.
- Under **Service account roles**, assign `view-users` from the `realm-management` client so Notifications can look up the customer’s verified email address.

Restart Notifications.Worker after changing these settings so it requests a fresh token.

## Run the API gateway directly on your machine

Start Catalog on port `5080` and Orders on port `5082`. From the repository root, run the gateway in Development.

```powershell
dotnet run --project src/Gateway.Api --no-launch-profile -- --environment Development --urls http://localhost:5090
```

Use `http://localhost:5090` as the base URL in Postman for this setup.

| Method | Path | Authentication |
|---|---|---|
| `GET` | `/products` | Public |
| `GET` | `/orders/{orderId}` | Bearer token for the order owner |
| `POST` | `/orders/{orderId}/cancel` | Bearer token for the order owner |

To test cancellation, use the ID of a confirmed, unpaid order.