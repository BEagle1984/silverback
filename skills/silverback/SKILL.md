---
name: silverback
description: Silverback, the .NET message bus for Kafka and MQTT (the `Silverback.*` NuGet packages). Use in any project referencing it when the task involves producing, consuming, publishing or subscribing to messages, configuring Kafka or MQTT clients, the transactional outbox, error policies or tests of message flows, when reviewing such code, or when upgrading from Silverback v4.
license: MIT
---

# Silverback

A Silverback application has three parts:

- **Configuration**: the producers, consumers and their typed endpoints, declared once. Serialization, routing, keys, headers, retries, commits and the outbox are all configured here.
- **Publishing**: application code injects `IPublisher` and publishes plain objects.
- **Subscribers**: plain classes whose public methods take the message as first parameter.

Code that needs more plumbing than that (its own consume loop, `Confluent.Kafka` or `MQTTnet` types, manual serialization, manual commits, retry loops) is usually reimplementing a feature. Find the feature first.

This skill describes **Silverback 5**. Check the version the project references: most code samples found online, and most of what you remember, may be [v4](#v4-names), whose configuration API was entirely different.

## Workflow

1. **Read the existing setup.** Search for `AddSilverback`, `IBrokerClientsConfigurator`, `AddKafkaClients` and `AddMqttClients`. Add the new endpoint to the existing producer, consumer or client, since each one opens its own connections. From another module, use the same client name: the endpoints are merged into the existing client.
2. **Pick the API** from [the table below](#which-api), then read the matching reference file before writing code.
3. **Configure only what differs from the defaults.** Every setting you write must change the behavior for a reason you can state. [Look up](#looking-things-up) the default before setting a value.
4. **Test the flow** end to end with the in-memory broker ([testing](references/testing.md)), with no need for a real broker or hand-written mocks.

## Which API

| Need | Use |
|---|---|
| Publish a message | `IPublisher.PublishAsync(message)` |
| Set a header, key or topic for one message | `IPublisher.WrapAndPublishAsync(message, envelope => ...)`, when the endpoint doesn't [set the same one](references/producing.md#key) |
| Publish many messages, or map a source (database query, file, API response) to messages | `IPublisher.WrapAndPublishBatchAsync(source, item => message)` |
| Set the key or the headers the same way for all messages | `SetKafkaKey` and `AddHeader` on the endpoint, or `[KafkaKeyMember]` (not with the outbox) and `[Header]` on the message |
| Mock the publisher in a unit test | Inject `IIntegrationPublisher`, which declares the `WrapAndPublish*` methods (extension methods on `IPublisher`) |
| Publish atomically with a database change | [Transactional outbox](references/consistency.md) |
| Handle a consumed message | A subscriber method taking `MyMessage`, or `IInboundEnvelope<MyMessage>` for the key and headers |
| Handle many messages at once (e.g. bulk insert) | `EnableBatchProcessing` and a subscriber taking `IAsyncEnumerable<MyMessage>` |
| Retry, skip or dead-letter failed messages | `OnError` on the consumer endpoint |
| Process exactly once with respect to the database | [Client-side offset storage](references/consistency.md) |
| Send a message from outside the application under test | `IProducer`, from the testing helper |

`IProducer` is the internal building block behind `IPublisher`. Calling it from application code skips the endpoint's produce strategy, so the messages of an endpoint configured with `StoreToOutbox` go straight to the broker, outside the transaction. Application code uses `IPublisher`.

## Configuration and publishing

A complete Kafka setup, with nothing but the required settings and those that matter to this application:

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("orders-producer", producer => producer
            .Produce<OrderExported>("orders-out", endpoint => endpoint
                .ProduceTo("orders")
                .SetKafkaKey(message => message?.OrderId))
            .Produce<DeadLetter>("orders-dlq", endpoint => endpoint
                .ProduceTo("orders-dlq")))
        .AddConsumer("orders-consumer", consumer => consumer
            .WithGroupId("billing")
            .AutoResetOffsetToEarliest()
            .Consume<OrderExported>("orders-in", endpoint => endpoint
                .ConsumeFrom("orders")
                .OnError(policy => policy.Retry(3).ThenMoveTo("orders-dlq")))))
    .AddScopedSubscriber<OrderSubscriber>();
```

- `DeadLetter` is an empty class that is never published. The messages are routed by type, so declaring the dead-letter endpoint as `Produce<OrderExported>` would also send it every published order.
- `AutoResetOffsetToEarliest` makes a new consumer group read the messages already in the topic. Without it, the group starts from the end.
- The client and endpoint names are optional, except for the endpoints using the outbox, but they make the logs readable.
- For larger setups, implement `IBrokerClientsConfigurator` and register it with `AddBrokerClientsConfigurator<T>()`. Feature modules can extend the setup with `services.ConfigureSilverback()`. Call `WithConnectionToMessageBroker` only once in the whole application: a second call registers the pipeline twice and breaks the consumers.

Exporting a database query to Kafka is a single call, which streams the rows. Split the larger tables into [chunks of some thousand rows](references/producing.md#publishing-many-messages):

```csharp
public class OrderExporter
{
    private readonly IPublisher _publisher;

    private readonly AppDbContext _dbContext;

    public OrderExporter(IPublisher publisher, AppDbContext dbContext)
    {
        _publisher = publisher;
        _dbContext = dbContext;
    }

    public Task ExportAsync(CancellationToken cancellationToken) =>
        _publisher.WrapAndPublishBatchAsync(
            _dbContext.Orders.AsNoTracking().AsAsyncEnumerable(),
            order => new OrderExported(order.Id, order.Total),
            cancellationToken);
}
```

Awaiting `PublishAsync` in a loop waits for the broker to acknowledge each message before sending the next one: in the project's benchmark it is about a thousand times slower than `WrapAndPublishBatchAsync`.

## Mistakes to check for

Go through this list on every change you write or review:

- **A message published but never produced.** `PublishAsync` with a type that no `Produce<T>` matches only reaches the in-process subscribers, without any error. `WrapAndPublishAsync` and `WrapAndPublishBatchAsync` throw a `RoutingException` instead.
- **A swallowed exception.** A subscriber that returns normally commits the message. Let the exceptions escape, for `OnError` to handle them. Without `OnError`, the consumer stops at the first failure.
- **A message dropped on purpose.** `ThenSkip` commits the failed message and loses it. Use it only when that's acceptable, otherwise `ThenMoveTo`.
- **Several subscribers for the same consumed message.** They share one outcome: if one fails, the retry invokes all of them again. Use one subscriber per message type and call the other actions from it.
- **A subscriber that isn't idempotent.** The delivery is at least once: the same message can be processed again after a crash, a rebalance or a retry.
- **A public helper method in a subscriber class.** Every public method is subscribed, so one taking the message, or a base type such as `object`, is also invoked for each message. Make the helpers private.

## v4 names

| v4 | v5 |
|---|---|
| `AddKafkaEndpoints`, `AddMqttEndpoints` | `AddKafkaClients`, `AddMqttClients` |
| `AddOutbound<T>(endpoint => ...)` | `AddProducer(producer => producer.Produce<T>(endpoint => ...))` |
| `AddInbound<T>(endpoint => ...)` | `AddConsumer(consumer => consumer.Consume<T>(endpoint => ...))` |
| `Configure(config => config.GroupId = ...)` | Fluent methods: `WithGroupId(...)` |
| `IEndpointsConfigurator`, `AddEndpointsConfigurator` | `IBrokerClientsConfigurator`, `AddBrokerClientsConfigurator` |
| `IEventPublisher`, `ICommandPublisher`, `IQueryPublisher`, `UseModel()` | `IPublisher` with the `Silverback.Core.Model` extensions, such as `PublishEventAsync` |
| `IBroker`, `IBrokerCollection` | `IPublisher`, `IConsumerCollection` |

Migrating an application: <https://silverback-messaging.net/guides/migration-v5.html>.

## References

- [Producing](references/producing.md): batches, keys, headers, routing, tombstones, serialization.
- [Consuming](references/consuming.md): subscribers, batch processing, error policies, parallelism, and why a consumer receives nothing or stopped.
- [Consistency](references/consistency.md): the outbox, exactly-once processing and Kafka transactions.
- [Testing](references/testing.md): the in-memory Kafka and MQTT brokers.
- [MQTT](references/mqtt.md): what differs from Kafka. Read it first for any MQTT task.

## Looking things up

- **Signatures and defaults**: the XML documentation in the package, at `~/.nuget/packages/silverback.integration.kafka/<version>/lib/net10.0/Silverback.Integration.Kafka.xml` (likewise for the other packages). The properties of `KafkaConsumerConfiguration`, `KafkaProducerConfiguration` and `MqttClientConfiguration` state the defaults. Most of the other settings are passed as they are to the client library, whose defaults apply.
- **Guides and runnable samples**: <https://silverback-messaging.net/llms.txt> lists the guides, the samples and the release notes with a description. The pages under `/v4/` are for the old version.
