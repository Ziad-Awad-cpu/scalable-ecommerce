# Local Keycloak setup

1. Copy `.env.example` to `.env` in the repository root.
2. Replace both placeholder values with separate local client secrets.
3. Run `docker compose up -d`.
4. Open http://localhost:8080/admin/.

Local bootstrap admin credentials are defined in compose.yaml.

The ecommerce realm is imported automatically on a fresh database.
An existing realm is preserved; startup import does not update it.

The template excludes customer accounts. Create local test users
through the Keycloak admin console.

Configure each API's Authentication:ClientSecret using .NET user secrets:
- Orders.Api: ORDERS_SERVICE_CLIENT_SECRET
- Payments.Api: PAYMENTS_SERVICE_CLIENT_SECRET

For an existing installation, use the current Keycloak client secrets.
Changing .env does not rotate secrets in an existing realm.

Never commit .env, raw realm exports, access tokens, or real credentials.
This Compose configuration is for local development.