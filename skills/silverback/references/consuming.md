# Consuming

Guide: <https://silverback-messaging.net/guides/broker/consuming/basics.html>

Silverback runs the consume loop, creates a service scope per message and commits the offset (Kafka) or acknowledges the message (MQTT) when the subscriber completes.

## Subscribers

```csharp
public class OrderSubscriber
{
    private readonly AppDbContext _dbContext;

    public OrderSubscriber(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task OnOrderExportedAsync(OrderExported message, CancellationToken cancellationToken)
    {
        _dbContext.Invoices.Add(new Invoice { OrderId = message.OrderId, Total = message.Total });

        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
```

Register it with `AddScopedSubscriber<T>()` when it uses scoped services, otherwise with `AddSingletonSubscriber<T>()`. The method name is free. The parameters after the message are resolved from the scope.

Take `IInboundEnvelope<OrderExported>` instead of the message to read the headers (`envelope.Headers`), the key (`envelope.GetKafkaKey()`) or the topic (`envelope.Endpoint.RawName`).

If the topic can contain tombstones, take the envelope and check `envelope.IsTombstone`, or add a method taking `Tombstone<OrderExported>`. In a batch, take `IAsyncEnumerable<IInboundEnvelope<OrderExported>>`. The plain message types don't match a tombstone, which then stops the consumer as unhandled.

## Batch processing

To process many messages with a single database round trip, enable it on the endpoint with the maximum size and the maximum time to wait for a batch to fill:

```csharp
.Consume<OrderExported>("orders-in", endpoint => endpoint
    .ConsumeFrom("orders")
    .EnableBatchProcessing(100, TimeSpan.FromSeconds(5)))
```

```csharp
public class OrderBatchSubscriber
{
    private readonly AppDbContext _dbContext;

    public OrderBatchSubscriber(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task OnOrdersExportedAsync(IAsyncEnumerable<OrderExported> messages, CancellationToken cancellationToken)
    {
        await foreach (OrderExported message in messages.WithCancellation(cancellationToken))
        {
            _dbContext.Invoices.Add(new Invoice { OrderId = message.OrderId, Total = message.Total });
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
```

- Take `IAsyncEnumerable<T>`: `IEnumerable<T>` works as well, but blocks a thread per batch.
- Read the batch to the end, in a single subscriber. If several subscribers share a batch and one of them leaves the loop early, the partition can stall.
- The whole batch is committed, retried or skipped together.
- Kafka builds a batch per partition by default.

## Error policies

| Goal | Policy |
|---|---|
| Stop the consumer, losing nothing (default) | no `OnError` |
| Retry, then drop the message | `policy.Retry(3).ThenSkip()` |
| Retry with a delay, then dead-letter (see below) | `policy.Retry(3, retry => retry.WithExponentialDelay(TimeSpan.FromSeconds(1), 2)).ThenMoveTo("orders-dlq")` |
| Only for some exceptions | `policy.Retry(3, retry => retry.ApplyTo<TimeoutException>()).ThenStop()` |

- `Retry()` without a count retries forever.
- If the last policy of the chain fails or doesn't apply, the consumer stops.
- `ThenSkip` loses the failed message.
- `MoveTo` needs a producer endpoint for the destination, referenced by its name or topic. Declare it with a type of its own that is never published, such as `Produce<DeadLetter>("orders-dlq", endpoint => endpoint.ProduceTo("orders-dlq"))`. With `Produce<OrderExported>`, the published `OrderExported` messages would be routed to it as well.
- `MoveTo` can't move a batch or a chunked message: the next policy in the chain applies. `ThenSkip()` then loses the whole batch, and its callback receives only the first message. To keep the failed messages of a batch, either end the chain with `ThenStop()`, or catch the exception in the subscriber and store or publish the messages from there.
- The delays hold the partition. Keep the total below `max.poll.interval.ms` (5 minutes by default).

Details: <https://silverback-messaging.net/guides/broker/consuming/error-policies.html>

## Parallelism

Kafka processes the partitions in parallel and the messages of each partition in order, with no configuration. Use `LimitParallelism(n)` only to protect a downstream system. To scale further, add partitions or use batch processing, rather than starting tasks in the subscriber: the message is committed when the subscriber returns.

## Troubleshooting

- **The consumer receives nothing.** The group started from the end of the topic: call `AutoResetOffsetToEarliest()`. It applies only to a group without committed offsets.
- **`UnhandledMessageException`.** No subscriber matches the message type: the subscriber isn't registered, or its parameter type is wrong. The message can also be a tombstone, which a subscriber taking `OrderExported` doesn't receive: see [Subscribers](#subscribers). If unhandled messages are expected, call `IgnoreUnhandledMessages()` on the endpoint.
- **The consumer stopped.** A subscriber threw and no error policy handled it. Configure `OnError`, and add `AddConsumersCheck()` from `Silverback.Integration.HealthChecks` to notice it.
- **The wrong type is deserialized.** `Consume<T>` always deserializes to `T`. With several types in a topic, use `DeserializeJson(deserializer => deserializer.WithOptionalMessageTypeHeader())`.

More: <https://silverback-messaging.net/guides/faq.html>
