# Enterprise Integration

*The outbox, the message bus, webhooks, and the streaming surfaces.*

## Event flow end to end

```text
Aggregate raises a domain event
   ↓  (same transaction)
OutboxInterceptor writes an OutboxMessages row
   ↓  SaveChanges commits
UnitOfWork publishes to in-process MediatR handlers
   ↓  (background, every 5 s)
OutboxRelay reads unprocessed rows
   ├→ IMessageBus.PublishAsync        → RabbitMQ / in-memory
   └→ IWebhookDispatcher.DispatchAsync → subscriber deliveries
   ↓
Row marked processed; MaintenanceWorker trims after 7 days
```

The in-process publish happens immediately for handlers that need to react
synchronously within the request. The outbox relay is the durable path, and the
two are independent — an in-process handler that throws is logged, not rethrown,
because the transaction has already committed and the outbox row still exists.

## Why an outbox

Writing to the database and publishing to a broker are two systems. Without an
outbox you either publish before committing (and risk announcing something that
rolled back) or after committing (and risk losing it if the process dies). The
outbox makes the event part of the same transaction as the state change, then
relays it separately.

The consequence for consumers is explicit: **delivery is at-least-once**. A crash
between publishing and marking the row processed replays the event. Consumers
must be idempotent — the event id is stable across replays and is the natural
deduplication key.

Rows are abandoned after ten failed attempts so a poison message cannot block the
queue head.

## Event catalogue

| Event | Raised when |
| --- | --- |
| `AgentCreatedEvent`, `AgentUpdatedEvent`, `AgentDeletedEvent` | definition changes |
| `AgentStateChangedEvent` | lifecycle transition |
| `AgentExecutedEvent` | successful execution, with duration, tokens and cost |
| `AgentFailedEvent` | failed execution, with error code |
| `ConversationStartedEvent`, `MessageAppendedEvent`, `ConversationEscalatedEvent`, `ConversationClosedEvent` | conversation lifecycle |
| `DocumentIngestedEvent`, `DocumentIndexingFailedEvent` | ingestion outcome |
| `UserRegisteredEvent`, `PermissionChangedEvent`, `UserActivityEvent` | identity changes |
| `ApiKeyIssuedEvent`, `ApiKeyRevokedEvent` | credential lifecycle |
| `WakalaContractCreatedEvent`, `WakalaContractStatusChangedEvent`, `WakalaTransactionRecordedEvent`, `WakalaReportGeneratedEvent` | contract lifecycle |
| `SupportTicketCreatedEvent`, `SupportTicketStatusChangedEvent`, `SupportTicketEscalatedEvent` | ticket lifecycle |
| `DataChangedEvent`, `SystemAlertEvent`, `ConnectivityChangedEvent` | system-level |

Every event carries a `SchemaVersion` (currently 1). Add fields as optional and
bump the version rather than changing the meaning of an existing field — that is
what lets old and new consumers coexist during a rollout.

## Message bus

`IMessageBus` is transport-neutral. Two implementations ship:

* **`InMemoryMessageBus`** — the default. Correct for development, tests and
  single-instance deployments.
* **`RabbitMqMessageBus`** — topic exchange, durable queues, per-queue
  dead-letter exchange, manual acknowledgement, prefetch bound.

The RabbitMQ connection opens lazily, so the application still starts when the
broker is temporarily unavailable.

Acknowledgement policy distinguishes two failure modes:

* **Unparsable payload** → `BasicNack(requeue: false)`. It will never succeed, so
  it goes straight to the dead-letter exchange.
* **Handler exception** → `BasicNack(requeue: true)`. The failure may be
  transient, so the message is retried.

```json
"MessageBus": {
  "Provider": "RabbitMQ",
  "ConnectionString": "amqp://guest:guest@rabbitmq:5672/",
  "ExchangeName": "agentsystem.events",
  "DeadLetterExchange": "agentsystem.events.dlx",
  "PrefetchCount": 20
}
```

## Webhooks

### Delivery model

Deliveries are **persisted before being attempted**, so a crash mid-flight does
not lose the notification — `WebhookDeliveryWorker` picks it up.

Per subscription:

* an event-type filter (`*` for everything);
* an optional payload filter, `path=value` clauses joined by `&`, where `path` is
  a dotted JSON path into the event body;
* a retry budget with exponential backoff (`2^attempt` seconds, capped at one
  hour);
* a rate limit;
* a circuit breaker that opens after ten consecutive failures and resets after
  five minutes.

### Signature verification

Each delivery carries:

```text
X-AgentSystem-Event:     AgentExecutedEvent
X-AgentSystem-Timestamp: 1771286400
X-AgentSystem-Signature: sha256=<hex>
```

The signature is HMAC-SHA256 over `{timestamp}.{payload}`. The timestamp is
**inside** the signed material, so a captured request cannot be replayed later
with a fresh header. Receivers should reject a timestamp older than five minutes.

Verifying receiver, in Node:

```javascript
const crypto = require('crypto');

function verify(secret, body, signatureHeader, timestampHeader) {
  const age = Math.abs(Date.now() / 1000 - Number(timestampHeader));
  if (age > 300) return false;                       // replay window

  const expected = 'sha256=' + crypto
    .createHmac('sha256', secret)
    .update(`${timestampHeader}.${body}`)
    .digest('hex');

  return crypto.timingSafeEqual(Buffer.from(expected), Buffer.from(signatureHeader));
}
```

Use a constant-time comparison. A naive `===` leaks the signature one byte at a
time under timing analysis.

### Managing subscriptions

```http
POST /api/v1/webhooks
{
  "name": "Contract notifications",
  "url": "https://erp.example.com/hooks/agentsystem",
  "eventTypes": ["WakalaContractStatusChangedEvent", "WakalaTransactionRecordedEvent"],
  "filter": "data.tenantId=11111111-1111-1111-1111-111111111111",
  "maxRetries": 5,
  "rateLimitPerMinute": 120
}
```

The response contains the signing secret **once**. It is stored encrypted and
cannot be retrieved; if it is lost, call `POST /api/v1/webhooks/{id}/rotate-secret`.

`GET /api/v1/webhooks/{id}/deliveries` shows attempts, status codes, errors and
the next scheduled retry — the first place to look when a subscriber reports
missing events.

## Streaming

Two surfaces, deliberately different.

| | SSE (`POST /agents/{id}/stream`) | SignalR (`/hubs/agents`) |
| --- | --- | --- |
| Direction | server → client | bidirectional |
| Transport | plain HTTP | WebSocket, with fallbacks |
| Auth | `Authorization` header | header or `access_token` query parameter |
| Best for | simple token streaming, curl, server-side consumers | interactive UIs needing server-initiated pushes |

The query-parameter token exists because a browser cannot set an `Authorization`
header on a WebSocket handshake; `JwtBearerEvents.OnMessageReceived` accepts it
only for `/hubs` paths.

Every hub connection joins its tenant's group, so a broadcast can never cross a
tenant boundary. `AgentNotifier` is the injectable surface for background workers
that need to push to connected clients.

## Customising integration

### Subscribing to an event in process

```csharp
public sealed class ContractStatusHandler(IEmailSender email)
    : INotificationHandler<WakalaContractStatusChangedEvent>
{
    public async Task Handle(WakalaContractStatusChangedEvent notification, CancellationToken ct)
    {
        if (notification.To == WakalaContractStatus.Active)
        {
            await email.SendAsync("operations@example.com",
                $"Contract {notification.ContractId} is now active.", ct);
        }
    }
}
```

MediatR discovers it by assembly scan. Keep handlers fast and idempotent —
failures are logged, not retried in process.

### Adding a broker

```csharp
public sealed class KafkaMessageBus : IMessageBus { /* ... */ }

// Replaces the registration in AddMessaging.
services.AddSingleton<IMessageBus, KafkaMessageBus>();
```

The outbox relay is unchanged, because it depends on `IMessageBus` and nothing
else.

### Adding an event type

1. Add the record to `Domain/Events/DomainEvents.cs`, deriving from
   `DomainEventBase`.
2. Raise it from the aggregate with `Raise(...)`.

That is all. The outbox captures it by type name, the relay publishes it, and
subscribers can filter on it immediately — no registration anywhere.

### Changing webhook retry behaviour

`MaxRetries` is per subscription. The backoff curve and the circuit-breaker
threshold are constants on `WebhookDelivery` and `WebhookSubscription`; change
them there if the defaults do not suit your subscribers.

### Scaling SignalR beyond one instance

Session affinity handles the common case. For true horizontal scale-out add a
backplane:

```csharp
builder.Services.AddSignalR().AddStackExchangeRedis(redisConnectionString);
```

Then `sessionAffinity` in `k8s/service.yaml` can be relaxed to `None`.
