# Scalable Ecommerce

A microservice ecommerce backend built with **.NET 10**. It covers the full path from browsing products to checkout, payment and cancellation, with each service owning its own PostgreSQL database. The design focuses on correctness under retries, concurrency and partial failures: idempotent checkout, atomic stock reservation, a transactional outbox for events, and a notification worker with leases, retries and a dead-letter queue.

![.NET](https://img.shields.io/badge/.NET-10-512BD4) ![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17-4169E1) ![RabbitMQ](https://img.shields.io/badge/RabbitMQ-4-FF6600) ![Keycloak](https://img.shields.io/badge/Keycloak-26-4D4D4D) ![Docker](https://img.shields.io/badge/Docker-Compose-2496ED)

---

## Table of contents

1. [Features](#features)
2. [Architecture](#architecture)
3. [Services](#services)
4. [Tech stack](#tech-stack)
5. [Getting started](#getting-started)
6. [Configuration](#configuration)
7. [API reference](#api-reference)
8. [Domain model and state machines](#domain-model-and-state-machines)
9. [Key design decisions](#key-design-decisions)
10. [Messaging](#messaging)
11. [Security](#security)
12. [Observability](#observability)
13. [Testing](#testing)
14. [Troubleshooting](#troubleshooting)
15. [Project structure](#project-structure)

---

## Features

- **Product catalog** with keyset pagination (`limit` / `afterId`) and admin-only product and price management.
- **Per-customer cart** that validates products against the catalog.
- **Two-step checkout:** a price-locked quote (valid for 10 minutes), then confirmation.
- **Idempotent confirmation:** confirming the same quote again resumes the existing order instead of creating a duplicate.
- **Atomic stock reservation** in Inventory, with release on cancellation.
- **Simulated payments** with payment attempts, a per-order payment gate, and background reconciliation.
- **Safe cancellation** of unpaid orders that coordinates Payments and Inventory and can be retried after a failure.
- **Event-driven notifications:** an `OrderCancelled` event is published through a transactional outbox and turned into a customer email.
- **Distributed tracing** across HTTP calls and RabbitMQ with OpenTelemetry and Jaeger.
- **Integration tests** for Cart, Orders, Payments and Notifications, plus k6 load and concurrency scripts.

---

## Architecture

```mermaid
flowchart LR
    Client([Client / Postman]) -->|HTTPS + JWT| GW[Gateway.Api<br/>YARP]
    KC[(Keycloak<br/>OIDC)] -. tokens .- Client

    GW --> CAT[Catalog.Api]
    GW --> CART[Cart.Api]
    GW --> ORD[Orders.Api]
    GW --> PAY[Payments.Api]

    CART --> CAT
    ORD --> CART
    ORD --> CAT
    ORD -->|reserve / release| INV[Inventory.Api]
    ORD -->|close payment gate| PAY
    PAY -->|order details / verify| ORD

    ORD -->|outbox publisher| MQ[[RabbitMQ<br/>ecommerce exchange]]
    MQ --> NOTIF[Notifications.Worker]
    NOTIF -->|look up verified email| KC
    NOTIF -->|send| MAIL[Mailpit / Resend]

    CAT --- CDB[(catalog-db)]
    CART --- CRDB[(cart-db)]
    ORD --- ODB[(orders-db)]
    INV --- IDB[(inventory-db)]
    PAY --- PDB[(payments-db)]
    NOTIF --- NDB[(notifications-db)]
```

**Principles**

- **Database per service.** Each service owns its schema and EF Core migrations. Services never share tables.
- **Single entry point.** Clients call only the YARP gateway. Internal routes (stock reservations, payment gates, payment details) are not exposed through it.
- **Synchronous calls for decisions, events for side effects.** Checkout and cancellation call services over HTTP because they need an answer right away. Notifications react to events asynchronously.
- **Service-to-service authentication.** Internal calls use OAuth2 client-credentials tokens from Keycloak and are checked by named authorization policies.

---

## Services

| Service | Responsibility | Database | Background workers |
|---|---|---|---|
| **Gateway.Api** | YARP reverse proxy; the only public entry point | none | none |
| **Catalog.Api** | Products and prices | `catalog` | none |
| **Cart.Api** | The customer's cart | `cart` | none |
| **Orders.Api** | Checkout quotes, orders, cancellation, outbox | `orders` | `PendingStockWorker`, `PendingCancellationWorker`, `OutboxPublisherWorker` |
| **Inventory.Api** | Stock levels and reservations | `inventory` | none |
| **Payments.Api** | Payment attempts, simulated provider, payment gates | `payments` | `PendingPaymentWorker`, `OrderPaymentNotificationWorker` |
| **Notifications.Worker** | Consumes order events and sends emails | `notifications` | `Worker` (RabbitMQ consumer), `NotificationSenderWorker` |
| **Ecommerce.Contracts** | Shared event contracts (`OrderCancelled`) | none | none |

---

## Tech stack

| Area | Technology |
|---|---|
| Runtime | .NET 10, ASP.NET Core Minimal APIs |
| API gateway | YARP |
| Data | PostgreSQL 17, Entity Framework Core (Npgsql) |
| Messaging | RabbitMQ 4 (direct exchange, dead-letter exchange) |
| Identity | Keycloak 26 (OIDC, Authorization Code + PKCE, client credentials) |
| Email | Mailpit (local), Resend (provider adapter) |
| Observability | OpenTelemetry, Jaeger |
| Containers | Docker, Docker Compose |
| Testing | xUnit integration tests, k6, Postman |

---

## Getting started

### Prerequisites

- Docker and Docker Compose
- .NET 10 SDK
- `dotnet ef` (restored from `dotnet-tools.json`)
- PowerShell
- Postman

### 1. Configure secrets

```powershell
Copy-Item .env.example .env
```

Fill in the values in `.env` (see [Configuration](#configuration)). `.env` is ignored by Git, so keep it that way.

### 2. Start the infrastructure

The demo uses its own Compose project, `ecommerce-demo`, with separate database volumes. It uses the same host ports as the regular stack, so stop the regular stack first if it is running (`docker compose --profile staging stop`).

```powershell
docker compose -p ecommerce-demo --profile staging up -d `
  catalog-db cart-db orders-db inventory-db payments-db notifications-db `
  keycloak rabbitmq mailpit
```

### 3. Apply migrations and seed demo data

```powershell
dotnet tool restore --tool-manifest .\dotnet-tools.json
dotnet restore .\ScalableEcommerce.slnx
```

Then run the migration block from the [original setup guide](#appendix-migration-script). It reads each service's connection string from the Compose config, points it at the published host port, and runs:

```powershell
.\scripts\Apply-Migrations.ps1 -Database Catalog, Cart, Orders, Inventory, Payments, Notifications
.\scripts\Seed-FreshDemo.ps1 -ComposeProject ecommerce-demo
```

A fresh seed creates **Demo Checkout Product** priced at **100 EGP** with **5 units** in stock.

### 4. Start the services

```powershell
$env:MAILPIT_BASE_URL = 'http://mailpit:8025/'
docker compose -p ecommerce-demo --profile staging up -d --build `
  gateway-api inventory-api notifications-worker mailpit
```

Check that it is running:

```powershell
curl.exe -i http://localhost:15090/products     # catalog through the gateway
curl.exe -i http://localhost:15083/stock/1      # stock: should show 5 available
```

### 5. Create a demo customer in Keycloak

1. Open the [Keycloak Admin Console](http://localhost:8080/admin/) and sign in as `admin`.
2. In the `ecommerce` realm, go to **Users → Add user**. Create `demo-customer` with email `demo-customer@example.test`, first name `Demo` and last name `Customer`. Leave **Email verified** off and add the **Verify Email** required action.
3. On the **Credentials** tab, set a password and turn **Temporary** off.
4. Sign in at the [account console](http://localhost:8080/realms/ecommerce/account/), then open [Mailpit](http://localhost:8025) and click the verification link.

### 6. Get an access token in Postman

Use **OAuth 2.0** with these settings:

| Setting | Value |
|---|---|
| Grant type | Authorization Code (With PKCE) |
| Authorize using browser | On |
| Callback URL | `https://oauth.pstmn.io/v1/browser-callback` |
| Auth URL | `http://localhost:8080/realms/ecommerce/protocol/openid-connect/auth` |
| Access Token URL | `http://localhost:8080/realms/ecommerce/protocol/openid-connect/token` |
| Client ID | `ecommerce-postman` |
| Client secret | *(blank)* |
| Code challenge method | `S256` |

### 7. Run the end-to-end flow

Base URL: `http://localhost:15090`

| # | Request | Body | Save |
|---|---|---|---|
| 1 | `POST /cart/items` | `{"productId": 1, "quantity": 1}` | none |
| 2 | `POST /checkout/quotes` | *(empty)* | `id` as the quote ID |
| 3 | `POST /checkout/quotes/{quoteId}/confirm` | *(empty)* | `orderId` (expect `200`, `status: 1`) |
| 4 | `POST /orders/{orderId}/cancel` | *(empty)* | none (expect `status: 4`) |

**Expected result:** Mailpit receives an `Order <orderId> Cancelled` email, and `GET /stock/1` shows the reserved unit released.

Stop the demo but keep its data:

```powershell
docker compose -p ecommerce-demo --profile staging stop
```

---

## Configuration

### Environment variables (`.env`)

| Variable | Used by | Purpose |
|---|---|---|
| `ORDERS_SERVICE_CLIENT_SECRET` | Orders, Keycloak | Client-credentials secret for `orders-service` |
| `PAYMENTS_SERVICE_CLIENT_SECRET` | Payments, Keycloak | Client-credentials secret for `payments-service` |
| `NOTIFICATIONS_SERVICE_CLIENT_SECRET` | Notifications, Keycloak | Client-credentials secret for `notifications-service` |
| `RABBITMQ_USERNAME` / `RABBITMQ_PASSWORD` | RabbitMQ, Orders, Notifications | Broker credentials |
| `MAILPIT_BASE_URL` | Notifications | Mailpit API address in the demo |

Compose refuses to start if a required secret is missing (`${VAR:?Set VAR}`).

### Main service settings

| Key | Example | Notes |
|---|---|---|
| `ConnectionStrings__<Service>` | `Host=orders-db;Port=5432;...` | One per service |
| `Catalog__BaseUrl`, `Cart__BaseUrl`, `Inventory__BaseUrl`, `Payments__BaseUrl`, `Orders__BaseUrl` | `http://inventory-api:8080/` | Downstream service addresses |
| `Keycloak__Authority` | `http://localhost:8080/realms/ecommerce` | Token issuer |
| `Keycloak__MetadataAddress` | `http://keycloak:8080/realms/ecommerce/.well-known/openid-configuration` | Lets containers reach Keycloak by its internal name |
| `Authentication__TokenEndpoint`, `Authentication__ClientId`, `Authentication__ClientSecret` | `orders-service` | Service-to-service tokens |
| `RabbitMq__HostName`, `ExchangeName`, `NotificationsQueueName`, `OrderCancelledRoutingKey` | `rabbitmq` | Messaging topology |
| `RabbitMq__DeadLetterExchangeName`, `DeadLetterQueueName`, `DeadLetterRoutingKey` | `ecommerce.deadletters` | Dead-letter topology |
| `SimulatedPayments__Outcome` | `Succeeded` | Result the simulated provider returns |

Development-only email secrets (`Resend:ApiKey`, `Email:From`, `Email:DevelopmentRecipientOverride`) belong in Notifications.Worker's User Secrets.

### Ports

| Component | Host port |
|---|---|
| Gateway | `15090` (Compose) / `5090` (local `dotnet run`) |
| Catalog | `15080` |
| Inventory | `15083` |
| Keycloak | `8080` |
| RabbitMQ (AMQP / management UI) | `5672` / `15672` |
| Mailpit | `8025` |
| Jaeger | `16686` |
| PostgreSQL (catalog … notifications) | `5433` – `5438` |

All ports bind to `127.0.0.1` only.

---

## API reference

All public requests go through the gateway. "Customer" means a valid Keycloak user token; the service takes the customer ID from the token's `sub` claim, so a customer can only see and change their own cart, quotes and orders.

### Public routes (through the gateway)

| Method | Path | Auth | Description |
|---|---|---|---|
| `GET` | `/products?limit={n}&afterId={id}` | Public | List products (keyset pagination) |
| `GET` | `/cart/items` | Customer | Get the current cart |
| `POST` | `/cart/items` | Customer | Add an item: `{ "productId": int, "quantity": int }` |
| `DELETE` | `/cart/items/{productId}` | Customer | Remove an item |
| `POST` | `/checkout/quotes` | Customer | Create a price-locked quote from the cart. Returns `{ id, expiresAtUtc }` |
| `POST` | `/checkout/quotes/{quoteId}/confirm` | Customer | Confirm a quote into an order and reserve stock (idempotent) |
| `POST` | `/payments/attempts` | Customer | Start a payment: `{ "attemptId": guid, "orderId": guid }` |
| `GET` | `/orders/{orderId}` | Customer (owner) | Get an order |
| `POST` | `/orders/{orderId}/cancel` | Customer (owner) | Cancel a confirmed, unpaid order (idempotent) |

### Service-level routes (not routed by the gateway)

| Service | Method | Path | Auth |
|---|---|---|---|
| Catalog | `GET` | `/products/{id}` | Public |
| Catalog | `POST` | `/products` | `CatalogWrite` |
| Catalog | `PATCH` | `/products/{id}/price` | `CatalogWrite` |
| Orders | `GET` | `/checkout/preview` | Customer |
| Orders | `GET` | `/checkout/quotes/{quoteId}` | Customer |
| Orders | `POST` | `/orders/{orderId}/payments/{attemptId}/verify` | `PaymentsOrderVerify` |
| Orders | `GET` | `/internal/orders/{orderId}/payment-details` | `PaymentsOrderRead` |
| Inventory | `GET` | `/stock/{productId}` | Public |
| Inventory | `POST` | `/stock/reservations` | `OrdersInventoryReserve` |
| Inventory | `POST` | `/stock/reservations/{reservationId}/release` | `OrdersInventoryRelease` |
| Inventory | `POST` | `/stock/reservations/by-order/{orderId}/release` | `OrdersInventoryRelease` |
| Payments | `GET` | `/payments/attempts/{attemptId}` | `OrdersPaymentAttemptRead` |
| Payments | `POST` | `/internal/orders/{orderId}/payment-gate/close` | `OrdersPaymentGateClose` |

### Confirm quote: responses

| Status | Meaning |
|---|---|
| `200 OK` | Order confirmed and stock reserved: `{ orderId, status: 1 }` |
| `202 Accepted` | Order is in `PendingCancellation` |
| `404 Not Found` | Quote does not exist or belongs to another customer |
| `409 Conflict` | Quote expired or not pending, price or currency changed, product removed, or stock unavailable (order `Rejected`) |
| `502 Bad Gateway` / `504 Gateway Timeout` | A downstream service failed or timed out. Retry with the **same quote ID**. |

### Cancel order: responses

| Status | Meaning |
|---|---|
| `200 OK` | Order cancelled: `{ orderId, status: 4 }`. Also returned if it was already cancelled. |
| `202 Accepted` | Still `PendingCancellation`, for example `reason: "PaymentPending"` |
| `404 Not Found` | Order not found for this customer |
| `409 Conflict` | Order is not cancellable (not confirmed, or already paid). `reason: "PaymentSucceeded"` means a payment won the race and the order goes back to `Confirmed`. |
| `502` / `504` | A dependency failed. The order stays `PendingCancellation` and is retried. The body includes a `reason` such as `InventoryReleaseFailed` or `CancellationDependencyTimeout`. |

---

## Domain model and state machines

### Order status

| Value | Status |
|---|---|
| 0 | `PendingStock` |
| 1 | `Confirmed` |
| 2 | `Rejected` |
| 3 | `PendingCancellation` |
| 4 | `Cancelled` |

```mermaid
stateDiagram-v2
    [*] --> PendingStock: quote confirmed
    PendingStock --> Confirmed: stock reserved
    PendingStock --> Rejected: insufficient stock
    Confirmed --> PendingCancellation: cancel (unpaid)
    PendingCancellation --> Cancelled: payment gate closed + stock released
    PendingCancellation --> Confirmed: payment already succeeded
    Cancelled --> [*]
    Rejected --> [*]
```

Other enums: **QuoteStatus** `Pending → Accepted | Expired`; **OrderPaymentStatus** `Unpaid | Paid`; **ReservationStatus** `Active | Released`; **PaymentAttemptStatus** `Pending | Succeeded | Declined`.

---

## Key design decisions

### 1. Idempotent checkout confirmation

The `Orders` table has a **unique index on `CheckoutQuoteId`**, so one quote can only ever produce one order. On confirmation:

1. If an order for this quote already exists, the service **resumes** it (retries the stock reservation) instead of creating another one.
2. Otherwise it claims the quote with a conditional update: `UPDATE … SET Status = Accepted WHERE Status = Pending AND ExpiresAtUtc > clock_timestamp()`. Only one concurrent request can succeed.
3. If two requests still race, the loser hits the unique-index violation, rolls back and returns the winner's order.

This means a client that times out can safely send the same confirmation again. The `checkout-concurrent.js` k6 script tests this with parallel confirmations.

### 2. Price verification at confirmation

Each quote line stores the unit price and currency. Before creating the order, Orders checks every line against the live catalog and returns `409` if anything changed, so the customer is never charged a price they didn't see.

### 3. Recoverable intermediate states

Long operations are split into states that are saved before calling other services: `PendingStock` and `PendingCancellation`. If a dependency fails, the order stays in that state. Background workers (`PendingStockWorker` and `PendingCancellationWorker`, every 30 s) finish the job, or the client can retry the same request.

### 4. Cancellation versus payment race

Cancelling first asks Payments to **close the order's payment gate**. If no payment is in progress, the gate closes and no new payment can start. If a payment is pending, cancellation waits (`202`). If a payment already succeeded, the order goes back to `Confirmed` and cancellation returns `409`. Only after the gate is closed does Inventory release the stock.

### 5. Transactional outbox

The status change to `Cancelled` and the `OrderCancelled` outbox message are written **in the same database transaction**. `OutboxPublisherWorker` publishes unpublished messages to RabbitMQ every 5 seconds (in batches of 10) and marks them published. An event is never lost if the broker is down, and it is never published for a change that was rolled back.

### 6. Reliable notification delivery

Notifications.Worker saves each event as a `NotificationDelivery` row and processes it separately:

- **Deduplication** by event ID, so a redelivered message doesn't send a second email.
- **Leases** (`LeaseId`, `LeaseExpiresAtUtc`) so only one worker instance handles a delivery at a time.
- **Scheduled retries** with `NextAttemptAtUtc`. When the retry window runs out, the delivery is flagged for manual review (`ReviewRequiredAtUtc`, `ReviewReason`) instead of retrying forever.
- **Verified email lookup** through the Keycloak Admin API, so an email is sent only to the customer's verified address.
- **Pluggable email senders** behind `IEmailSender` (`MailpitEmailSender`, `ResendEmailSender`).

---

## Messaging

| Item | Value |
|---|---|
| Exchange | direct exchange (`RabbitMq:ExchangeName`) |
| Event | `orders.order-cancelled.v1` → `OrderCancelled(EventId, OrderId, CustomerId, CancelledAtUtc)` |
| Queue | `notifications.order-cancelled` |
| Dead-letter exchange | `ecommerce.deadletters` |
| Dead-letter routing key | `notifications.order-cancelled.invalid` |

Malformed or invalid messages are rejected and sent to the dead-letter queue. Notifications.Worker declares the exchanges, queues and bindings at startup. The dead-letter link is set by a RabbitMQ policy: in the management UI, go to **Admin → Policies** and create `notifications-cancellation-dlx` for the pattern `^notifications\.order-cancelled$` with `dead-letter-exchange` and `dead-letter-routing-key` set as above. See `infra/rabbitmq/README.md`.

---

## Security

- **Customers** sign in through Keycloak with Authorization Code + PKCE. APIs validate JWTs against the `ecommerce` realm.
- **Ownership checks:** every customer query filters by both the resource ID and the customer ID from the token. Another customer's order returns `404`, so its existence is not revealed.
- **Service accounts** (`orders-service`, `payments-service`, `notifications-service`) use client credentials. Each internal endpoint requires a specific named policy.
- **Least privilege:** `notifications-service` has only the `view-users` role from `realm-management`.
- **Secrets** live in `.env` or User Secrets and are never committed. Compose fails fast if one is missing.
- **Network:** every published port binds to `127.0.0.1`.

> **Existing realms:** a fresh import of `infra/keycloak/ecommerce-realm.json` sets everything up. For an older realm, open **Clients → notifications-service**, add `kc-admin-api` as a **Default** client scope, assign the `view-users` service-account role, then restart Notifications.Worker.

---

## Observability

OpenTelemetry traces cover HTTP calls and RabbitMQ messages. The W3C trace context (`TraceParent`, `TraceState`) is stored on the outbox row and on the notification delivery, so one cancellation shows as a single trace from the API call to the email.

```powershell
docker compose up -d jaeger
```

1. Run Orders, Payments, Inventory and Notifications in `Development`.
2. Cancel a confirmed, unpaid order.
3. Open [Jaeger](http://localhost:16686), select `orders-api`, and open the latest `POST /orders/{orderId}/cancel` trace.
4. After Notifications processes the event, refresh it to see the `outbox.publish`, `order-cancelled.consume` and `notification.process` spans. A successful send is tagged `notification.outcome = sent`.

---

## Testing

### Integration tests

| Project | Covers |
|---|---|
| `Cart.Api.IntegrationTests` | Cart authorization and catalog validation (stubbed Catalog) |
| `Orders.Api.IntegrationTests` | Cancellation flow and dependency failures (stubbed Keycloak, Payments, Inventory) |
| `Payments.Api.IntegrationTests` | Payment attempts and gates |
| `Notifications.Worker.IntegrationTests` | Event handling and delivery processing (fake email sender and resolver) |

```powershell
dotnet test .\ScalableEcommerce.slnx
```

### Load and concurrency tests (k6)

| Script | Purpose |
|---|---|
| `catalog-baseline.js` | Baseline throughput for the catalog |
| `checkout-concurrent.js` | Concurrent quote confirmations (4 virtual users) to check that no duplicate orders are created |

```powershell
$env:CHECKOUT_TOKEN = '<access token>'
k6 run -e CHECKOUT_TOKEN=$env:CHECKOUT_TOKEN .\checkout-concurrent.js
```

---

## Troubleshooting

| Problem | Fix |
|---|---|
| "Port is already allocated" | Run `docker ps` to see which stack owns the port, and stop it. |
| `demo-customer` can't sign in | Check that `ecommerce-demo-keycloak-1` owns port `8080`. Each Compose project has its own Keycloak database. |
| Order stays at `status: 0` (`PendingStock`) | Check `GET http://localhost:15083/stock/{productId}`. Once Inventory responds, confirm again with the **same quote ID**. |
| Cancel returns `202` or `502` | The order is in `PendingCancellation`. Call cancel again, or wait for `PendingCancellationWorker` (30 s). |
| No email in Mailpit | Check the outbox (`PublishedAtUtc`), the RabbitMQ queue and dead-letter queue, and the Keycloak `notifications-service` scope and role. |

---

## Project structure

```
scalable-ecommerce/
├── compose.yaml               # Full stack: databases, services, Keycloak, RabbitMQ, Mailpit, Jaeger
├── .env.example               # Secrets template
├── ScalableEcommerce.slnx
├── catalog-baseline.js        # k6 load test
├── checkout-concurrent.js     # k6 concurrency test
├── infra/
│   ├── keycloak/              # ecommerce realm export
│   └── rabbitmq/              # dead-letter policy setup
├── scripts/
│   ├── Apply-Migrations.ps1
│   └── Seed-FreshDemo.ps1
├── src/
│   ├── Gateway.Api/
│   ├── Catalog.Api/
│   ├── Cart.Api/
│   ├── Orders.APi/            # Endpoints/, Services/, Workers/, Data/, Migrations/
│   ├── Inventory.Api/
│   ├── Payments.Api/          # Providers/ (simulated), Workers/
│   ├── Notifications.Worker/  # Services/ (email senders, handlers), Workers/
│   └── Ecommerce.Contracts/   # Shared event records
└── tests/
    ├── Cart.Api.IntegrationTests/
    ├── Orders.Api.IntegrationTests/
    ├── Payments.Api.IntegrationTests/
    └── Notifications.Worker.IntegrationTests/
```

---

## Appendix: migration script

Run this in a fresh PowerShell window from the repository root after the databases have started. It reads the demo connection strings from Compose without printing them and points them at the published host ports.

```powershell
$demoConfigJson = docker compose -p ecommerce-demo --profile staging config --format json
if ($LASTEXITCODE -ne 0) { throw 'Could not read the demo Compose configuration.' }

$demoConfig = $demoConfigJson | ConvertFrom-Json -ErrorAction Stop
$databases = @('Catalog', 'Cart', 'Orders', 'Inventory', 'Payments', 'Notifications')
$previousConnections = @{}

try {
    foreach ($database in $databases) {
        $prefix = $database.ToLowerInvariant()
        $appService = if ($database -eq 'Notifications') { 'notifications-worker' } else { "$prefix-api" }
        $key = "ConnectionStrings__$database"

        $binding = docker compose -p ecommerce-demo port "$prefix-db" 5432
        if ($LASTEXITCODE -ne 0 -or $binding -notmatch ':(\d+)$') { throw "Could not find the host port for $prefix-db." }
        $port = $Matches[1]

        $connection = $demoConfig.services.$appService.environment.$key
        if ($connection -notmatch '^Host=[^;]+;Port=\d+;') { throw "Missing or unexpected connection string for $appService." }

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
    Remove-Variable demoConfigJson, demoConfig, connection, hostConnection, previousConnections -ErrorAction SilentlyContinue
}
```
## License

This project is licensed under the [MIT License](LICENSE).
