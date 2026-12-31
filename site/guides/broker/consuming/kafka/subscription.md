---
uid: kafka-subscription
description: "Subscribe Kafka consumers to topics by consumer group, by pattern or with static partition assignment, and control partition processing concurrency."
---

# Kafka Subscription and Partition Assignment

Silverback supports the standard Kafka consumer group subscription flow and manual (static) partition assignment.

## Subscribe (Consumer Group)

In consumer group mode, Kafka assigns partitions automatically and balances them across instances with the same group id.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

## Subscribe by Pattern

A topic starting with `^` is a regular expression: the consumer subscribes all the topics matching it, and Kafka balances their partitions across the consumer group, as it does for the topics subscribed by name.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("my-group")
            .Consume<OrderEvent>("endpoint1", endpoint => endpoint
                .ConsumeFrom("^orders-[a-z]+$"))));
```

Topic names and patterns can be mixed, in the same endpoint or across the endpoints of the same consumer. Each message is routed to the endpoint subscribing its topic by name, if any, and otherwise to the first endpoint (in configuration order) with a matching pattern.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("my-group")
            .Consume<PaymentEvent>("payments", endpoint => endpoint
                .ConsumeFrom("payments", "^payments-[a-z]+$"))
            .Consume<LegacyOrderEvent>("legacy-orders", endpoint => endpoint
                .ConsumeFrom("orders-legacy"))
            .Consume<OrderEvent>("orders", endpoint => endpoint
                .ConsumeFrom("^orders-[a-z]+$"))));
```

> [!Note]
> In the example above, the messages from `orders-legacy` are routed to the `legacy-orders` endpoint, even though the topic also matches `^orders-[a-z]+$`.

With the classic group protocol, the topics created or deleted after the consumer started are picked up at the next topic metadata refresh, which happens every 5 minutes by default and triggers a rebalance. Use `WithTopicMetadataRefreshIntervalMs` to change the interval. With the consumer group protocol (`WithGroupProtocol(GroupProtocol.Consumer)`), the broker evaluates the pattern and updates the assignment itself.

With the default offset reset (`latest`), the messages written to a new topic before the consumer picks it up are skipped. Use `AutoResetOffsetToEarliest()` to consume them.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("my-group")
            .WithTopicMetadataRefreshIntervalMs(60000)
            .AutoResetOffsetToEarliest()
            .Consume<OrderEvent>("endpoint1", endpoint => endpoint
                .ConsumeFrom("^orders-[a-z]+$"))));
```

> [!Important]
> The subscribed topics are selected by librdkafka (classic group protocol) or by the broker (consumer group protocol, which requires Apache Kafka 4.0 or later), but Silverback routes the messages by evaluating the same pattern as a .NET regular expression. The consumer fails if it receives a message from a topic that the .NET regular expression doesn't match, so keep the patterns simple and use only syntax that all engines interpret the same way: for example `[0-9]` instead of `\d`, and no lookarounds or lazy quantifiers.
>
> Write the patterns to match the whole topic name, as in `^orders-.*` or `^orders-[a-z]+$`. With the classic group protocol, librdkafka accepts a match at the beginning of the name (`^orders-` matches `orders-eu`), while with the consumer group protocol the broker requires the pattern to match the entire name (`^orders-` only matches a topic named `orders-`). Silverback routes the messages (and the mocked Kafka assigns the topics) following the same rule, according to the configured group protocol.

> [!Note]
> A pattern can only be subscribed: it can't be combined with the static assignment of specific partitions or with a partitions provider (see below).

## Static Assignment

You can manage partition assignment manually by specifying the partitions to consume.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic", 0, 3, 5))));
```

> [!Note]
> The example above assigns partitions 0, 3, and 5 of `my-topic` to this consumer endpoint. Other overloads let you specify starting offsets or consume fixed partitions across multiple topics.

## Static Assignment from Topic Metadata

If you don't want to hardcode partition numbers, you can retrieve topic metadata and select partitions programmatically.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom(
                    "my-topic",
                    partitions => partitions
                        .Where(p => p.Partition % 2 == 0)
                        .Select(p => new TopicPartitionOffset(p, Offset.Beginning))))));
```

## Static Assignment from the Beginning

`ConsumeFromBeginning` statically assigns all the partitions of the specified topics, retrieved from the topic metadata, and consumes them from the beginning, regardless of the offsets committed to Kafka. The overloads accepting specific partitions or a function selecting them are available as well.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .DisableOffsetsCommit()
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFromBeginning("my-topic"))));
```

> [!Note]
> Unlike `ConsumeFrom`, `ConsumeFromBeginning` always assigns the partitions statically, therefore the topic patterns aren't supported. With `DisableOffsetsCommit` no group id is needed. A client side offset store (see <xref:kafka-offset>) still applies, and the partitions are then consumed from the stored offsets. Combine it with the catch-up to be notified once the topics are fully consumed (see <xref:kafka-catch-up>).

## Partition Processing and Concurrency

By default, partitions are processed in parallel (one queue per partition). Messages in the same partition are always processed sequentially.

You can limit concurrency using `LimitParallelism` or disable partition-based parallelism using `ProcessAllPartitionsTogether`.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .ProcessAllPartitionsTogether()
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

## Pause, Resume and Seek

The <xref:Silverback.Messaging.Broker.IKafkaConsumer>, retrieved from the <xref:Silverback.Messaging.Broker.IConsumerCollection>, can pause and resume its partitions, or move them to another position.

```csharp
IKafkaConsumer consumer = (IKafkaConsumer)consumers["consumer1"];

consumer.Pause([new TopicPartition("my-topic", 0)]);
consumer.Resume([new TopicPartition("my-topic", 0)]);
consumer.Seek(new TopicPartitionOffset("my-topic", 0, 42));
```

- A paused partition stays paused until it's resumed or the client reconnects, also if a message has to be retried. The messages already fetched are still processed.
- `Seek` cancels the processing in progress, like a stop of the consumer, and drops the messages already fetched. The message at the new offset is the next one to be processed, once the subscribers returned. Only a message that was about to be passed to its subscriber can still reach it right after `Seek` returned, with its `CancellationToken` already canceled. A pending retry doesn't undo the seek.
- `Offset.Beginning` and `Offset.End` can be used as well. The client looks up the actual offset in the background, so with `Offset.End` the messages produced right after the seek can be skipped. Until the next message is consumed, avoid pausing and resuming the partition or seeking it again: the client would repeat the lookup half a second later, skipping the messages produced in the meantime or overriding the new offset. A rebalance has the same effect.
- An offset that doesn't exist (anymore) is reset according to the `AutoOffsetReset`, but only once the subscribers returned: with `Latest`, the messages produced until then are skipped.
- The messages of a batch or chunked message that isn't completed yet aren't committed by a seek. A message of a stream is committed only if the subscriber completes it and asks for the next one. After seeking forward, the messages that weren't committed aren't consumed again.
- With `ProcessAllPartitionsTogether`, seeking a partition also cancels the processing of the other ones, which restart from their first uncommitted message.
- A message that is skipped or moved by the [error policies](xref:error-policies) after the seek isn't committed. It's processed again if the client reconnects or the partition is reassigned before a later message of its partition is committed, or in any case if another partition was sought with `ProcessAllPartitionsTogether`.
- The new offset is lost if the client reconnects or the partition is reassigned: the partition is then consumed from the committed offset or, with a static assignment, from the configured one. A seek alone doesn't change the committed offset. After seeking back, it's lowered by the first commit that includes a message of the partition processed since then. With the auto-commit, that's only when the client disconnects or the partition is revoked: if the application crashes, or the partition is lost (e.g. after a session timeout), before the messages up to the previous committed offset are processed again, the rest of them is skipped. With `CommitOffsetEach`, the next commit already lowers it: the lower the value, the shorter that time. With a [client-side offset store](xref:kafka-offset), the partition is consumed from after the last stored offset instead, once a message was processed after the seek, but never from before the configured offset (or the one returned by an `IKafkaPartitionsAssignedCallback`).
- If the offset of a partition goes back by itself, for example because the topic was deleted and created again, it has the same effect as a `Seek` to that offset. It's logged as a warning (`OffsetWentBack`, see [Logging](xref:logging)).

> [!Important]
> Throw the `OperationCanceledException` caused by the seek as is. If a subscriber wraps it in another exception (e.g. the `RpcException` of a gRPC client), it's handled as a failure by the error policies and can stop the consumer. Only if the subscriber was waiting for the next message of a batch or stream, or for the next chunk of a message processed [incrementally](xref:consuming-chunking), its failure is ignored and not logged.
>
> The other way round, any `OperationCanceledException` thrown after the seek counts as its cancellation, even if it has another cause (e.g. a timed out HTTP request): the error policies aren't applied, and after seeking forward the message isn't consumed again. If the subscriber must fail in that case, throw another exception.

## Callbacks

Use broker callbacks to react to partition assignment/revocation events. See <xref:broker-callbacks>.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:consuming>
- <xref:broker-callbacks>
