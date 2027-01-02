---
uid: broker-callbacks
description: "Hook into Silverback broker client lifecycle events with callback handlers, including Kafka consumer and producer callbacks and MQTT client connection events."
---

# Broker Callbacks

Broker callbacks let you react to the lifecycle events raised by the broker clients (Kafka consumers and producers, MQTT clients): by all of them, by the ones of a broker or by a single one.

> [!Tip]
> To execute custom code when an error policy is applied, see the [error policy callbacks](xref:error-policies#callbacks).

## Callback Levels

A callback is registered at the level of the event it handles, or at a higher one to handle it for more clients:

| Level | Registered on | Invoked for | Marker interface |
| --- | --- | --- | --- |
| Global | `AddSilverback()` | The events that concern all clients together | <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsCallback> |
| Broker-wide | `AddKafka(kafka => ...)`, `AddMqtt(mqtt => ...)` | Every client of that broker | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback>, <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerCallback>, <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientCallback> |
| Client | `AddConsumer(...)`, `AddProducer(...)` (Kafka), `AddClient(...)` (MQTT) | That client only | The same as the broker-wide ones |

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka(kafka => kafka
            .OnClientError(context => ...)))           // Broker-wide: every Kafka consumer
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            .OnPartitionsAssigned(context => ...)      // Client: this consumer only
            .Consume<MyMessage>(endpoint => endpoint
                .ConsumeFrom("my-topic"))))
    .OnBrokerClientsConnected(context => ...);         // Global
```

Each callback interface extends the marker interface of its level, so a class that has no callback for a level can't be registered there: adding a producer callback to a consumer, for example, doesn't compile.

> [!Important]
> A class is invoked only for the events of the level it's registered at. If it implements callbacks of more than one, register it at each of them: a class implementing both <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> and <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsAssignedCallback>, for example, has to be added globally and in `AddKafka` (or to the consumer). The same goes for the callbacks of a consumer and of a producer, when they're added to the single clients.

The callbacks are invoked one after the other: the broker-wide ones first, then the ones of the client, both in the order they were registered. If one throws, the following ones aren't invoked for that event. If the handler of one can't be created, none is invoked.

## Registering a Callback

### With a Delegate

Each event has an `On...` method at every level it applies to. Use it for the code that needs no other service.

```csharp
.AddConsumer(consumer => consumer
    .OnPartitionsRevoked(context => Console.WriteLine($"Revoked {context.Partitions.Count} partitions"))
    ...)
```

### With a Handler Class

Implement one or more callback interfaces and register the class with `AddCallback`, available at every level, when the callback needs other services.

```csharp
.AddConsumer(consumer => consumer
    .AddCallback<MyCallback>()
    ...)
```

```csharp
public class MyCallback : IKafkaPartitionsRevokedCallback
{
    private readonly ILogger<MyCallback> _logger;

    public MyCallback(ILogger<MyCallback> logger)
    {
        _logger = logger;
    }

    public void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context) =>
        _logger.LogInformation("{Consumer} lost {Count} partitions", context.Consumer.DisplayName, context.Partitions.Count);
}
```

The handler is resolved in a new scope for each event, so its dependencies can be scoped. It doesn't have to be registered in the service collection:

- If it isn't, a new instance is created for each event, and it isn't disposed.
- If it is, its lifetime applies. Register it as singleton if it keeps a state from one event to the next.

If the class passed to `AddCallback` isn't abstract, only the events that it handles itself are considered, even if the service collection resolves it to a derived class that handles more. Use an interface, an abstract class or a factory in that case.

`AddCallback` also accepts an instance, or a factory receiving the `IServiceProvider` of the scope. The factory is invoked for every event of that level, and the handler it returns isn't disposed, unless it's resolved from that `IServiceProvider`.

> [!Note]
> The handler is created when the event is raised: a dependency that can't be resolved doesn't keep the application from starting, but fails the event, and is logged as an error. The exceptions are the <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConfiguredCallback>, which is invoked while the application starts and makes it fail, and for the same reason every factory, interface or abstract class registered globally, whatever the resolved handler implements. If the event is an assignment of partitions, the consumer doesn't consume anything. Register the class in the service collection as well, to have its dependencies verified together with the other services (`ValidateOnBuild`, enabled by default in the development environment).

### The Context

Every callback receives a single context object, which describes the event and its source: the <xref:Silverback.Messaging.Broker.IKafkaConsumer>, the Kafka producer client (<xref:Silverback.Messaging.Broker.Callbacks.KafkaProducerClientInfo>) or the MQTT client (<xref:Silverback.Messaging.Broker.Callbacks.MqttClientInfo>).

Some contexts have a property that can be set, to change how Silverback handles the event: `Handled` and `Offsets`, described below. All the callbacks of an event receive the same context, so each one sees what the previous ones set and can change it.

## Global Callbacks

- <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConfiguredCallback> (`OnBrokerClientsConfigured`)\
  Invoked immediately after the clients and endpoints have been configured, before the clients connect. It can be used to create the Kafka topics (see <xref:kafka-admin-client#create-topics-at-startup>).
- <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> (`OnBrokerClientsConnected`)\
  Invoked when all clients have been connected. An MQTT client counts as connected as soon as it starts connecting, even if the broker can't be reached yet.

### Example: Publish a Message Once Connected

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(...)
    .AddCallback<StartupNotifier>();
```

```csharp
public class StartupNotifier : IBrokerClientsConnectedCallback
{
    private readonly IPublisher _publisher;

    public StartupNotifier(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public async Task OnBrokerClientsConnectedAsync(BrokerClientsConnectedCallbackContext context) =>
        await _publisher.PublishAsync(new ApplicationStarted(), context.CancellationToken);
}
```

> [!Important]
> The application waits for the <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> to complete before it stops, since the callback can still be producing. Pass the `CancellationToken` of the context, which is canceled when the application is stopping, to every call that can take long: otherwise a callback that publishes to an MQTT broker that can't be reached, for example, keeps the application from stopping. A callback canceled that way is logged as information, not as an error, and the following ones aren't invoked.

## Kafka Callbacks

[Confluent.Kafka](https://github.com/confluentinc/confluent-kafka-dotnet) (used by the Kafka integration) exposes events for partition assignments, errors, statistics, and more. Silverback surfaces those events as callbacks.

The callbacks that the client invokes while it's polling are synchronous, and the consumer doesn't receive any message until they return. The ones that Silverback raises (offsets committed, end of partition and caught up) are asynchronous.

> [!Important]
> The services resolved for a synchronous callback are disposed synchronously. A scoped or transient service that implements `IAsyncDisposable` must implement `IDisposable` too, otherwise the callback fails after the handlers were invoked, and an error is logged. If the event is an assignment of partitions, the consumer doesn't consume anything, and the statistics make it reconnect each time. This concerns the handler and its dependencies, and also a handler of asynchronous events only, if it's registered with a factory, an interface or an abstract class, since it's then created for every event of its level.

### Consumer Callbacks

Available callbacks for Kafka consumers. The `On...` methods of the log and of the statistics are named `OnConsumerLog` and `OnConsumerStatistics` at the broker-wide level.

- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsAssignedCallback> (`OnPartitionsAssigned`)\
  Triggered when the consumer receives a new partition assignment. Set `Offsets` in the context to change the offsets to start from.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsRevokedCallback> (`OnPartitionsRevoked`)\
  Triggered when partition assignments are revoked, once the subscribers processing their messages returned. It's also triggered when they are lost (e.g. after a session timeout), but without waiting for the subscribers: don't release resources that they may still be using.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaOffsetCommittedCallback> (`OnOffsetsCommitted`)\
  Triggered in the background when the consumer committed offsets, or failed to. It isn't invoked for each message: the commits requested during another one are merged, and so are the results reported before a call begins, e.g. while the previous one is running. It isn't part of the processing: a stop of the consumer that it requests waits for the messages in progress. Don't wait in it for the client to connect, disconnect or reconnect, nor for the consumer to start, which can block forever. An exception is logged and has no other effect, except that the callbacks registered after it aren't invoked for the same commit.\
  When the application stops, the producers are disconnected at the same time as the consumers: a message produced by the callback can fail then, and it's lost, since the offset is already committed and the callback isn't invoked again for it.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerErrorCallback> (`OnClientError`)\
  Triggered when the underlying client reports an error, not when the processing of a message fails (see [error policy callbacks](xref:error-policies#callbacks)). Set `Handled` in the context to prevent Silverback from logging it.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerStatisticsCallback> (`OnStatistics`)\
  Triggered when consumer statistics are received (requires `StatisticsIntervalMs > 0`).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerLogCallback> (`OnLog`)\
  Triggered when the underlying client logs a message. Set `Handled` in the context to prevent Silverback from logging it. The message of an exceeded `MaxPollIntervalMs` is handled by Silverback before the callbacks are invoked, whatever they set, unless the handler of one of them can't be created.
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionEofCallback> (`OnEndOfPartitionReached`)\
  Triggered when the consumer reaches the end of a partition (requires `EnablePartitionEof = true` or the catch-up to be enabled).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCaughtUpCallback> (`OnCaughtUp`)\
  Triggered when the consumer is caught up with its assigned partitions (requires the catch-up to be enabled, see <xref:kafka-catch-up>).

#### Example: Reset Offsets on Partition Assignment

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer(consumer => consumer
            .WithGroupId("my-group")
            // Reset the offset to the beginning for each assigned partition
            .OnPartitionsAssigned(context => context.Offsets =
                [.. context.Partitions.Select(partition => new TopicPartitionOffset(partition, Offset.Beginning))])
            .Consume<MyMessage>(endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

With the cooperative sticky strategy or the consumer group protocol, keep all the provided partitions: only their offsets can be changed.

### Producer Callbacks

Available callbacks for Kafka producers, whose `On...` methods are named `OnProducerLog` and `OnProducerStatistics` at the broker-wide level:

- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerStatisticsCallback> (`OnStatistics`)\
  Triggered when producer statistics are received (requires `StatisticsIntervalMs > 0`).
- <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerLogCallback> (`OnLog`)\
  Triggered when the underlying client logs a message. Set `Handled` in the context to prevent Silverback from logging it.

## MQTT Callbacks

MQTT clients expose connect/disconnect lifecycle events.

- <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientConnectedCallback> (`OnConnected`)\
  Triggered when the client successfully connects to the broker. If the connection is lost while the callback is running, the client connects again without waiting for it, and the callback is triggered again once it returned. The messages that it's publishing at that moment can fail.
- <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientDisconnectingCallback> (`OnDisconnecting`)\
  Triggered when the client is about to disconnect or reconnect because it was requested, not when the connection is lost unexpectedly. If it fails, `DisconnectAsync` throws and the client stays connected, but its consumer is stopped: call `StartAsync` to consume again. A reconnection doesn't throw: it's repeated after 5 seconds, invoking the callback again, and the consumer is stopped until then. If the client is being disconnected because of a failed message (see the [Stop policy](xref:error-policies)), the failure is only logged, and the consumer stays stopped until `StartAsync` is called. If the client isn't connected to the broker at that moment, for example because the connection was lost, it's disconnected or reconnected anyway, and `DisconnectAsync` still throws.\
  If the connection is lost, before or while the client is being disconnected, it isn't established again until the client is disconnected, and the messages produced by the callback fail: don't retry them until they succeed, or the client is never disconnected. The messages wait for the connection instead if the client hasn't connected to the broker yet since `ConnectAsync` or `ReconnectAsync` was called, for example because the broker is unreachable or rejects the connection, and the disconnection waits with them: limit how long the callback waits.

### Example: Publish a Message When the Client Connects

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient(client => client
            .WithClientId("my-client")
            .AddCallback<ConnectionNotifier>()
            .Produce<ClientConnectedMessage>(endpoint => endpoint
                .ProduceTo("clients/connected"))));
```

```csharp
public class ConnectionNotifier : IMqttClientConnectedCallback
{
    private readonly IPublisher _publisher;

    public ConnectionNotifier(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public async Task OnClientConnectedAsync(MqttClientConnectedCallbackContext context) =>
        await _publisher.PublishAsync(new ClientConnectedMessage(context.Client.Name));
}
```

## Additional Resources

- [API Reference](xref:Silverback)
