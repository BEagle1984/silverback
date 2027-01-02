---
uid: kafka-catch-up
description: "Consume all Kafka partitions assigned to a consumer until their end and get notified once all messages are processed, for example to load the in-memory state of a service before it starts."
---

# Kafka Catch-Up

Some topics must be fully consumed before the application, or part of it, can start: for example, to load the in-memory state of a service. A consumer can catch up with the partitions assigned to it: it consumes each partition until its end and notifies once all of them are caught up, meaning that they reached their end and all their messages are processed.

## Enabling the Catch-Up

Use `NotifyWhenCaughtUp` to keep consuming once caught up, or `DisconnectWhenCaughtUp` to disconnect the consumer. Combined with `ConsumeFromBeginning` (see [Static Assignment from the Beginning](xref:kafka-subscription#static-assignment-from-the-beginning)) and `DisableOffsetsCommit`, the consumer reads the whole topic every time it connects, without a group id.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("state-loader", consumer => consumer
            .DisconnectWhenCaughtUp()
            .DisableOffsetsCommit()
            .Consume<StateEvent>(endpoint => endpoint
                .ConsumeFromBeginning("state-topic"))));
```

The catch-up works with consumer groups as well: it then covers the partitions assigned to that consumer only, and the consumer is caught up only once at least one partition is assigned to it. A member joining a group may receive an empty assignment first and its partitions in a later rebalance (e.g. with the cooperative sticky assignor).

## Getting Notified

Use `OnCaughtUp` to be notified when the consumer is caught up.

```csharp
.AddConsumer("state-loader", consumer => consumer
    .DisconnectWhenCaughtUp()
    .DisableOffsetsCommit()
    .OnCaughtUp(context =>
    {
        // The state is loaded
        return Task.CompletedTask;
    })
    .Consume<StateEvent>(endpoint => endpoint
        .ConsumeFromBeginning("state-topic")));
```

If the callback needs other services, implement an <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCaughtUpCallback> and register it with `AddCallback` instead (see <xref:broker-callbacks>).

```csharp
.AddConsumer("state-loader", consumer => consumer
    .AddCallback<StateLoadedCallback>()
    ...);
```

```csharp
public class StateLoadedCallback : IKafkaConsumerCaughtUpCallback
{
    private readonly StateStore _stateStore;

    public StateLoadedCallback(StateStore stateStore)
    {
        _stateStore = stateStore;
    }

    public Task OnConsumerCaughtUpAsync(KafkaConsumerCaughtUpCallbackContext context)
    {
        _stateStore.MarkAsLoaded();
        return Task.CompletedTask;
    }
}
```

Alternatively, await <xref:Silverback.Messaging.Broker.IKafkaConsumer.WaitUntilCaughtUpAsync(System.Threading.CancellationToken)>, for example in a hosted service that must not start before the state is loaded. The returned task completes before the callbacks are invoked.

> [!Important]
> Awaiting the catch-up in `IHostedService.StartAsync`, as in the example below, blocks the startup of the following hosted services. It works with the default connection mode (`BrokerClientConnectionMode.Startup`, see <xref:broker>), if the hosted service is registered after Silverback. Otherwise, the consumer is connected only after the startup, and `StartAsync` would wait forever: await the catch-up in a `BackgroundService` instead.

```csharp
public class StartupService : IHostedService
{
    private readonly IConsumerCollection _consumers;

    public StartupService(IConsumerCollection consumers)
    {
        _consumers = consumers;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IKafkaConsumer consumer = (IKafkaConsumer)_consumers["state-loader"];
        await consumer.WaitUntilCaughtUpAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
```

## Behavior

* The consumer is caught up when every partition assigned to it reached its end and all the messages before the end are processed (or skipped by an error policy). The end is reached when the consumer catches up with the messages written so far: a consumer that can't keep up with the producers never catches up (see also the end of partition limitation below).
* A pending batch is completed as soon as the end of the partition is reached, without waiting for it to be full or for its `MaxWaitTime`. A stream doesn't have to end: it's enough that its messages are processed.
* A partition ending with an incomplete chunked message, or with a custom sequence that is still open, is caught up once the messages before it are processed: the chunked message or the sequence is consumed once complete. With `DisconnectWhenCaughtUp` that's after the next connection, unless the partition is resumed. If the other partitions, or the callbacks that delay the disconnection, take longer than its timeout, the sequence or the message is discarded, since it can't be completed while the partition is paused at its end. Only the timeout of a [buffered](xref:consuming-chunking#timeout) chunked message doesn't elapse meanwhile. Once the partition is resumed, every timeout runs as usual: the message or the sequence is discarded if the rest of it doesn't arrive in time, and only a part of the timeout may be left at that point.
* The messages filtered out or unhandled at the end of a batch don't prevent the consumer from catching up: they're committed as soon as the previous messages are processed.
* The end of a partition is the one it had when the consumer first reached it. If the messages before it are consumed again, for example because of the [retry policy](xref:error-policies), a restart of the consumer or a [seek](xref:kafka-subscription#pause-resume-and-seek), the partition is caught up only once it's consumed up to its end again, or up to its new end if its offsets went back by themselves (e.g. because the topic was recreated). A partition whose messages are all processed stays caught up instead: if it's sought back, the consumer can be notified, and disconnected, before its messages are consumed again. Seeking to the end skips the messages, and the partition is caught up once the ones already being processed complete.
* The partitions assigned to the consumer once it's caught up are ignored, and the notification is sent once per connection: each reconnect starts a new catch-up, while stopping and starting the consumer continues the same one.
* With a consumer group, a partition revoked by a rebalance, or lost, before it's caught up is dropped from the catch-up, which then covers only the partitions the consumer keeps. A member that never gets a partition never catches up: pass a cancellation token to `WaitUntilCaughtUpAsync` if it may happen.
* With `DisconnectWhenCaughtUp`, each partition is paused as soon as it reaches its end, and the consumer is disconnected after the callbacks are invoked. Connect it again (via `IBrokerClient.ConnectAsync`) to start a new catch-up, from the committed offsets or, with a static assignment, from the configured offsets (unless a client side offset store is used). A partition whose messages are all processed stays paused also if it's sought back, until it's resumed via <xref:Silverback.Messaging.Broker.IKafkaConsumer>, while one ending with an incomplete message or sequence is consumed up to its end again right away, unless the consumer was stopped and started again in the meantime. A partition that is sought past its end isn't consumed either, until it's resumed or the consumer connects again. A partition that is resumed at its end isn't paused again, unless it's sought back, it's assigned again by a rebalance, or its offsets go back by themselves: it's then paused at its end, and the messages that follow it and weren't committed yet are consumed after the next connection.
* The catch-up relies on the end of partition events, which are enabled regardless of `EnablePartitionEof`. The <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionEofCallback> is therefore invoked as well. With `DisconnectWhenCaughtUp` it isn't guaranteed to be invoked for every partition, since the consumer can be disconnected before.

> [!Note]
> The consumer is disconnected rather than stopped, because a stopped consumer doesn't poll: in a consumer group, it would keep its partitions unconsumed until `max.poll.interval.ms` elapses and it's removed from the group.

> [!Important]
> The end of a partition is reported only when a fetch request returns no new message. The broker holds each fetch request until some data is available, for up to `fetch.wait.max.ms` (500 ms by default), so a partition receiving a message more often than that may never report its end, even though the consumer keeps up with it, and the consumer never catches up. If the topic is written continuously, lower `fetch.wait.max.ms` via `WithFetchWaitMaxMs` (e.g. to 50 ms), at the cost of more fetch requests.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:kafka-subscription>
- <xref:broker-callbacks>
- <xref:sample-kafka-catch-up> sample
