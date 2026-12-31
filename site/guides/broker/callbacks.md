---
uid: broker-callbacks
description: "Hook into Silverback broker client lifecycle events with callback handlers, including Kafka consumer and producer callbacks and MQTT client connection events."
---

# Broker Callbacks

Broker callbacks let you react to lifecycle events raised by broker clients (Kafka consumers/producers, MQTT clients, etc.).

> [!Tip]
> To execute custom code when an error policy is applied, see the [error policy callbacks](xref:error-policies#callbacks).

## Register a Callback Handler

To handle callbacks, implement one (or more) callback interfaces and register your handler as an `IBrokerClientCallback`.

You can register the handler with the desired lifetime:

- `AddSingletonBrokerClientCallback<THandler>()`
- `AddScopedBrokerClientCallback<THandler>()`
- `AddTransientBrokerClientCallback<THandler>()`

## Generic Callback

The following callback applies to all broker implementations:

- <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConfiguredCallback>\
  Invoked immediately after clients and endpoints have been configured.

### Example

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer(...)
        .AddConsumer(...))
    .AddSingletonBrokerClientCallback<MyCallbackHandler>();
```

```csharp
public class MyCallbackHandler : IBrokerClientsConfiguredCallback
{
    public async Task OnBrokerClientsConfiguredAsync()
    {
        // Perform required initialization logic.
    }
}
```

This callback runs before the clients connect, so it can be used to create the Kafka topics (see <xref:kafka-admin-client#create-topics-at-startup>).

## Kafka-Specific Callbacks

[Confluent.Kafka](https://github.com/confluentinc/confluent-kafka-dotnet) (used by the Kafka integration) exposes events for partition assignments, errors, statistics, and more. Silverback surfaces those events as callbacks.

### Consumer Callbacks

Available callbacks for Kafka consumers:

- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsAssignedCallback>\
  Triggered when the consumer receives a new partition assignment.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsRevokedCallback>\
  Triggered when partition assignments are revoked, once the subscribers processing their messages returned. It's also triggered when they are lost (e.g. after a session timeout), but without waiting for the subscribers: don't release resources that they may still be using.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaOffsetCommittedCallback>\
  Triggered in the background when the consumer committed offsets, or failed to. It isn't invoked for each message: the commits requested during another one are merged, and so are the results reported before a call begins, e.g. while the previous one is running. It isn't part of the processing: a stop of the consumer that it requests waits for the messages in progress. Don't wait in it for the client to connect, disconnect or reconnect, nor for the consumer to start, which can block forever. An exception is logged and has no other effect, except that the callbacks registered after it aren't invoked for the same commit.\
  When the application stops, the producers are disconnected at the same time as the consumers: a message produced by the callback can fail then, and it's lost, since the offset is already committed and the callback isn't invoked again for it.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerErrorCallback>\
  Triggered when an error occurs.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerStatisticsCallback>\
  Triggered when consumer statistics are received (requires `StatisticsIntervalMs > 0`).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerLogCallback>\
  Triggered when the consumer logs a message.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionEofCallback>\
  Triggered when the consumer reaches the end of a partition (requires `EnablePartitionEof = true` or the catch-up to be enabled).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCaughtUpCallback>\
  Triggered when the consumer is caught up with its assigned partitions (requires the catch-up to be enabled, see <xref:kafka-catch-up>).

#### Example: Reset Offsets on Partition Assignment

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(...))
    .AddSingletonBrokerClientCallback<OffsetsResetCallbackHandler>();
```

```csharp
public class OffsetsResetCallbackHandler : IKafkaPartitionsAssignedCallback
{
    public IEnumerable<TopicPartitionOffset>? OnPartitionsAssigned(
        IReadOnlyCollection<TopicPartition> topicPartitions,
        IKafkaConsumer consumer)
    {
        // Reset offset to beginning for each assigned partition.
        return topicPartitions.Select(tp => new TopicPartitionOffset(tp, Offset.Beginning));
    }
}
```

With the cooperative sticky strategy or the consumer group protocol, return all the provided partitions: only their offsets can be changed.

### Producer Callbacks

Available callbacks for Kafka producers:

- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerStatisticsCallback>\
  Triggered when producer statistics are received (requires `StatisticsIntervalMs > 0`).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerLogCallback>\
  Triggered when the producer logs a message.

## MQTT-Specific Callbacks

MQTT clients expose connect/disconnect lifecycle events.

- <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientConnectedCallback>\
  Triggered when the client successfully connects to the broker. If the connection is lost while the callback is running, the client connects again without waiting for it, and the callback is triggered again once it returned. The messages that it's publishing at that moment can fail.
- <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientDisconnectingCallback>\
  Triggered when the client is about to disconnect or reconnect because it was requested, not when the connection is lost unexpectedly. If it fails, `DisconnectAsync` throws and the client stays connected, but its consumer is stopped: call `StartAsync` to consume again. A reconnection doesn't throw: it's repeated after 5 seconds, invoking the callback again, and the consumer is stopped until then. If the client is being disconnected because of a failed message (see the [Stop policy](xref:error-policies)), the failure is only logged, and the consumer stays stopped until `StartAsync` is called. If the client isn't connected to the broker at that moment, for example because the connection was lost, it's disconnected or reconnected anyway, and `DisconnectAsync` still throws.\
  If the connection is lost, before or while the client is being disconnected, it isn't established again until the client is disconnected, and the messages produced by the callback fail: don't retry them until they succeed, or the client is never disconnected. The messages wait for the connection instead if the client hasn't connected to the broker yet since `ConnectAsync` or `ReconnectAsync` was called, for example because the broker is unreachable or rejects the connection, and the disconnection waits with them: limit how long the callback waits.

### Example: Publish a Message When the Client Connects

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .AddClient(...))
    .AddSingletonBrokerClientCallback<ConnectionCallbackHandler>();
```

```csharp
public class ConnectionCallbackHandler : IMqttClientConnectedCallback
{
    private readonly IPublisher _publisher;

    public ConnectionCallbackHandler(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public async Task OnClientConnectedAsync(MqttClientConfiguration configuration) =>
        await _publisher.PublishAsync(new ClientConnectedMessage());
}
```

## Additional Resources

- [API Reference](xref:Silverback)
