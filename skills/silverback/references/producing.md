# Producing

Guide: <https://silverback-messaging.net/guides/broker/producing/basics.html>

## Publishing many messages

`WrapAndPublishBatchAsync` sends all messages without waiting for each acknowledgment, and completes when all of them are acknowledged.

It takes either the messages or a source with a mapping function, plus an optional action to configure each envelope. With a mapping function, that action also receives the source item:

```csharp
await publisher.WrapAndPublishBatchAsync(
    orders,
    order => new OrderExported(order.Id, order.Total),
    (envelope, order) => envelope.AddHeader("x-region", order.Region),
    cancellationToken);
```

- **Split a large source into chunks.** The Kafka client buffers up to 100,000 unacknowledged messages by default and throws `Local: Queue full` beyond that, leaving the export incomplete:

```csharp
IAsyncEnumerable<Order> orders = dbContext.Orders.AsNoTracking().AsAsyncEnumerable();

await foreach (Order[] chunk in orders.Chunk(10_000).WithCancellation(cancellationToken))
{
    await publisher.WrapAndPublishBatchAsync(
        chunk,
        order => new OrderExported(order.Id, order.Total),
        cancellationToken);
}
```

- **Pass an `IAsyncEnumerable<T>` to stream.** An `IQueryable<T>` binds to the `IEnumerable<T>` overload and runs the query synchronously: call `AsAsyncEnumerable()`.
- **Use an `IReadOnlyCollection<T>` (a list or an array) when the message type is routed to more than one endpoint.** A stream can be read only once, so the other sources throw.
- **The batch is routed by its declared type**, such as `OrderExported`, as with `WrapAndPublishAsync`, while `PublishAsync` uses the actual type of the message. A batch declared as a base type isn't routed to the endpoints of the derived types.
- **The batch isn't atomic.** If a message fails, the call throws, but the others may have been produced already. Publishing the batch again duplicates them. For all or nothing, use the outbox or a Kafka transaction ([consistency](consistency.md)).
- **With the PostgreSQL outbox, load the rows first** (`ToListAsync`) if the query runs in the enlisted transaction: the outbox writes through the same connection, which is busy as long as the query is being read. The Entity Framework outbox accepts a stream, but holds all messages in memory until it saves them at the end.

## Key

The Kafka key decides the partition. The messages with the same key stay in order. Without a key, there is no ordering guarantee between messages. Choose one way to set it. If several are used, the first in this list wins:

1. On the endpoint: `.SetKafkaKey(message => message?.OrderId)`. It **overwrites the key set on the envelope**, even with null.
2. On the envelope, when the key isn't part of the message: `envelope => envelope.SetKafkaKey("42")`. This overload takes only a string.
3. On the message: `[KafkaKeyMember]` on one or more properties. It's **ignored by the endpoints storing to the outbox**, which then produce without a key: use `SetKafkaKey` on those.

## Headers

- The same for all messages: `.AddHeader("x-source", "billing")` or `.AddHeader("x-priority", message => message?.Priority)` on the endpoint.
- From a property of the message: `[Header("x-priority")]`, with `[JsonIgnore]` to leave it out of the body.
- For one message: `envelope => envelope.AddHeader("x-priority", 1)`. A header with the same name configured on the endpoint overwrites it.

Silverback already adds the message type and the tracing headers.

## Topic

`ProduceTo` takes a fixed topic or a function of the message or the envelope. When only the publishing code knows the topic, configure `ProduceToDynamicTopic()` and set it with `envelope.SetKafkaDestinationTopic("my-topic")`.

To route by content, configure several endpoints for the same type with `Filter(message => ...)`. An endpoint has a single filter: the last call wins.

## Tombstone

To delete a record in a compacted topic, publish a null message with its key (the consumers must [handle it explicitly](consuming.md#subscribers)):

```csharp
await publisher.PublishAsync(new Tombstone<OrderExported>("42"));
```

In a batch, return null from the mapping function and set the key on the envelope. This requires an endpoint **without `SetKafkaKey`**, which can't read the key from a null message and would replace it with null, so that nothing is deleted:

```csharp
await publisher.WrapAndPublishBatchAsync(
    orders,
    order => order.IsDeleted ? null : new OrderExported(order.Id, order.Total),
    (envelope, order) => envelope.SetKafkaKey(order.Id.ToString(CultureInfo.InvariantCulture)),
    cancellationToken);
```

## Serialization

JSON with `System.Text.Json` is the default and needs no configuration. Customize it with `SerializeAsJson(...)`. Avro, Protobuf and JSON Schema need the `Silverback.Integration.Kafka.SchemaRegistry` package and, for example, `SerializeAsAvro(...)`.

## In-process subscribers

A message routed to a producer isn't delivered to the in-process subscribers, unless its endpoint is configured with `EnableSubscribing()`.

`IPublisher` is transient, so a singleton (such as a `BackgroundService`) can inject it to produce to a broker. Publishing to a scoped in-process subscriber needs a scope.
