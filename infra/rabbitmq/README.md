# Local RabbitMQ setup

Set RABBITMQ_USERNAME and RABBITMQ_PASSWORD in the ignored root .env file.

Start RabbitMQ:
docker compose up -d rabbitmq

Open http://localhost:15672 and sign in with those credentials.

Before processing messages, create this policy under Admin → Policies:

- Virtual host: /
- Name: notifications-cancellation-dlx
- Pattern: ^notifications\.order-cancelled$
- Apply to: Queues
- Priority: 1

Definition entries, both String:
- dead-letter-exchange: ecommerce.deadletters
- dead-letter-routing-key: notifications.order-cancelled.invalid

Notifications.Worker declares the main and dead-letter exchanges,
queues, and bindings at startup. The policy connects rejected messages
from the main queue to the dead-letter exchange.

RabbitMQ application credentials belong in each application's User Secrets.
Resend:ApiKey, Email:From, and Email:DevelopmentRecipientOverride belong
in Notifications.Worker's User Secrets.

Email delivery currently supports Development only and uses a recipient override.