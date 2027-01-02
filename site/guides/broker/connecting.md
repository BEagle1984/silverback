---
uid: broker
description: "Connect Silverback to Kafka or MQTT: install the integration package, configure clients and endpoints, choose connection modes and shut down gracefully."
---

# Connecting to a Message Broker

To connect Silverback to a message broker, reference the appropriate integration package.

# [Kafka](#tab/kafka)
```powershell
dotnet add package Silverback.Integration.Kafka
```
# [MQTT](#tab/mqtt)
```powershell
dotnet add package Silverback.Integration.MQTT
```
***

Once the package is referenced, add the broker to your Silverback configuration:

# [Kafka](#tab/kafka)
```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka());
```
# [MQTT](#tab/mqtt)
```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt());
```
***

You can also configure multiple brokers within the same application:

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .AddMqtt());
```

## Configuring Clients and Endpoints

The next step is configuring broker clients and endpoints for message consumption and production.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("my-topic"))
            .Produce<MyMessage2>(endpoint => endpoint
                .ProduceTo("my-topic-2")))
        .AddConsumer(consumer => consumer
            .WithGroupId("consumer1")
            .AutoResetOffsetToEarliest()
            .Consume<MyMessage3>(endpoint => endpoint
                .ConsumeFrom("my-topic-3")
                .OnError(policy => policy.Retry(3).ThenSkip()))
            .Consume<MyMessage4>(endpoint => endpoint
                .ConsumeFrom("my-topic-4")
                .EnableBatchProcessing(100, TimeSpan.FromSeconds(5))
                .OnError(policy => policy.Skip()))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient(client => client
            .WithClientId("my.client")
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("messages/my")
                .WithAtLeastOnceQoS()
                .Retain()
                .IgnoreNoMatchingSubscribers())
            .Consume(endpoint => endpoint
                .ConsumeFrom("messages/other")
                .WithAtLeastOnceQoS()
                .OnError(policy => policy.Skip()))
            .SendLastWillMessage<TestamentMessage>(lastWill => lastWill
                .SendMessage(new TestamentMessage { ... })
                .ProduceTo("testaments"))));
```
***

> [!Tip]
> A `KafkaProducer` can produce messages of different types to different topics (or the same message type to multiple topics). Similarly, a `KafkaConsumer` can consume messages from different topics. Each topic can have its own configuration (serializer/deserializer, etc.).\
> The same applies to MQTT clients and topics.

Since client configuration can become verbose, it’s best to separate it into a dedicated class using the <xref:Silverback.Messaging.Configuration.IBrokerClientsConfigurator> interface.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddBrokerClientsConfigurator<MyClientsConfigurator>();
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddBrokerClientsConfigurator<MyClientsConfigurator>();
```
***

# [Kafka](#tab/kafka)
```csharp
public class MyClientsConfigurator : IBrokerClientsConfigurator
{
    public void Configure(BrokerClientsConfigurationBuilder builder)
    {
        builder.AddKafkaClients(clients => clients
            .WithBootstrapServers("PLAINTEXT://localhost:9092")
            .AddProducer(producer => producer
                .Produce<MyMessage>(endpoint => endpoint
                    .ProduceTo("my-topic")))
            .AddConsumer(consumer => consumer
                .WithGroupId("consumer1")
                .AutoResetOffsetToEarliest()
                .Consume<MyOtherMessage>(endpoint => endpoint
                    .ConsumeFrom("my-other-topic")
                    .EnableBatchProcessing(100, TimeSpan.FromSeconds(5))
                    .OnError(policy => policy.Retry(3).ThenSkip()))));
    }
}
```
# [MQTT](#tab/mqtt)
```csharp
public class MyClientsConfigurator : IBrokerClientsConfigurator
{
    public void Configure(BrokerClientsConfigurationBuilder builder)
    {
        builder.AddMqttClients(clients => clients
            .ConnectViaTcp("localhost")
            .AddClient(client => client
                .WithClientId("my.client")
                .Produce<MyMessage>(endpoint => endpoint
                    .ProduceTo("messages/my")
                    .WithAtLeastOnceQoS()
                    .Retain()
                    .IgnoreNoMatchingSubscribers())
                .Consume(endpoint => endpoint
                    .ConsumeFrom("messages/other")
                    .WithAtLeastOnceQoS()
                    .OnError(policy => policy.Skip()))
                .SendLastWillMessage<TestamentMessage>(lastWill => lastWill
                    .SendMessage(new TestamentMessage { ... })
                    .ProduceTo("testaments"))));
    }
}
```
***

> [!Tip]
> <xref:Silverback.Messaging.Configuration.IBrokerClientsConfigurator> implementations are registered as scoped services. You can register multiple implementations to split the configuration and inject dependencies (e.g., `IOptions` or `DbContext`) to load variables dynamically.

## Connection Modes

By default, Silverback connects to the message broker when the application starts. However, you can modify this behavior.

You can postpone the connection to after the application has started using `BrokerClientConnectionMode.AfterStartup`.

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .WithConnectionOptions(new BrokerClientConnectionOptions
        {
            Mode = BrokerClientConnectionMode.AfterStartup
        }));
```

> [!Tip]
> [Callbacks](xref:broker-callbacks) can be used to execute custom code when the connection is established.

You can also completely disable automatic connection and handle it manually when needed.

```csharp
services
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka()
        .WithConnectionOptions(new BrokerClientConnectionOptions
        {
            Mode = BrokerClientConnectionMode.Manual
        }))
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("my-topic")))
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("consumer1")
            .Consume<MyOtherMessage>(endpoint => endpoint
                .ConsumeFrom("my-other-topic"))));
```

In this case, you must manually connect the clients:

```csharp
public class MyService
{
    private readonly IBrokerClientCollection _clients;

    public MyService(IBrokerClientCollection clients)
    {
        _clients = clients;
    }

    public async ValueTask ConnectAll()
    {
        await _clients.ConnectAllAsync();
    }
    
    public async ValueTask ConnectConsumer()
    {
        await _clients["consumer1"].ConnectAsync();
    }
    
    public async ValueTask ConnectProducer()
    {
        await _clients["producer1"].ConnectAsync();
    }
}
```

> [!Tip]
> Assigning names to clients helps manage them individually.

> [!Important]
> If your application is not using an `IHost` (`GenericHost` or `WebHost`), you must connect the clients manually as shown above.

## Graceful Shutdown

Silverback automatically disconnects consumers and producers gracefully when the application stops. This ensures consistency and is performed regardless of the connection mode.

> [!Important]
> If your application is not using an `IHost` (`GenericHost` or `WebHost`), you must take care of the clients' graceful shutdown manually.

## Consumer Management

You can monitor and control consumers programmatically.

The following example demonstrates how to monitor the total number of consumed messages, stop and start a consumer to temporarily pause it, and restart any consumers that have been disconnected due to an unhandled exception during message processing.

```csharp
public class ConsumerManagementService
{
    private readonly IConsumerCollection _consumers;

    public ConsumerManagementService(IConsumerCollection consumers)
    {
        _consumers = consumers;
    }

    public int GetTotalConsumedMessages()
    {
        int totalCount = 0;

        foreach (IConsumer consumer in _consumers)
        {
            totalCount += consumer.StatusInfo.ConsumedMessagesCount;
        }
        
        return totalCount;
    }
    
    public async ValueTask Start(string consumerName)
    {
        await _consumers[consumerName].StartAsync();
    }
    
    public async ValueTask Stop(string consumerName)
    {
        await _consumers[consumerName].StopAsync();
    }

    public async Task RestartDisconnectedConsumers()
    {
        // Start all the calls before waiting for them
        List<Task> connectTasks = [];

        foreach (IConsumer consumer in _consumers)
        {
            connectTasks.Add(consumer.Client.ConnectAsync().AsTask());
        }

        await Task.WhenAll(connectTasks);
    }
}
```

`ConnectAsync` returns immediately if the client is already connected, so it can be called for every consumer. If the client is being connected by another call, `ConnectAsync` waits for it, and throws the same exception if it fails. If the client is being disconnected, or is about to be because of a failed message, `ConnectAsync` waits for the disconnection and then connects it again. That's why the example starts all the calls before waiting for them: a slow subscriber would otherwise delay the restart of the other consumers. `ConnectAsync` also returns, without throwing, if the client is disconnected again in the meantime, and does nothing while the clients are being disconnected because the application is stopping: check the `Status` of the client. Call `StartAsync` for a consumer that is stopped although its client is still initialized.

`DisconnectAsync` always disconnects the client. If an event handler, an <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientDisconnectingCallback> or closing the connection fails (with Kafka, also because an <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsRevokedCallback> fails while closing a consumer with a group instance id), it throws the exception once the client is disconnected, or an `AggregateException` if there are several ones.

A consumer stopped with `StopAsync`, or by an error policy, stays stopped when its client reconnects, whether because of `ReconnectAsync` or of a lost connection. It's started again by `StartAsync`, or by `ConnectAsync` if its client was disconnected.

`StopAsync` waits for the subscribers that are processing a message, unless it's called with `waitUntilStopped: false`. If they are producing with another MQTT client that isn't connected to the broker, `StopAsync` and the shutdown of the application may therefore wait until the broker is available again. To avoid it, pass the `CancellationToken` of the subscriber when producing, and let the `OperationCanceledException` through, for the message being processed not to be committed or acknowledged. The produced message may still be published once the client is connected. The messages returned by the subscribers or moved by an error policy are always waited for.

> [!Tip]
> Assigning unique names to clients helps manage them programmatically.

### Managing the Consumer from a Subscriber

The code that processes the messages (e.g. a subscriber or an [error policy callback](xref:error-policies#callbacks)) can stop, start, disconnect or reconnect its own consumer. The example below subscribes to the <xref:Silverback.Messaging.Messages.IInboundEnvelope`1> to get the consumer of the message, and stops consuming once the warehouse stops accepting orders.

```csharp
public class OrderSubscriber
{
    private readonly IWarehouse _warehouse;

    public OrderSubscriber(IWarehouse warehouse)
    {
        _warehouse = warehouse;
    }

    public async Task HandleAsync(IInboundEnvelope<OrderCreated> envelope)
    {
        await _warehouse.ReserveAsync(envelope.Message);

        if (!_warehouse.IsAcceptingOrders)
            await envelope.Consumer.StopAsync();
    }
}
```

> [!Note]
> The consumer can also be retrieved from the <xref:Silverback.Messaging.Broker.IConsumerCollection> by its name, which is the name given to `AddConsumer` (Kafka) or `AddClient` (MQTT).

Since the consumer can only be stopped once that very processing has completed, these calls behave differently from the same calls made by other code:

- They don't wait for the consumer to be stopped, or for the client to be disconnected or reconnected, and a failure is only logged. This also applies to a task started by a subscriber, even once the subscriber has returned, until the processing of the partition or channel of its message is completed.
- After stopping, disconnecting or reconnecting, no further message is taken up until the consumer is started again, although a message that another partition or channel is taking up at that moment may still be processed. An incomplete batch, a stream that the subscriber leaves, an incomplete chunked message, or (with Kafka) a `BinaryMessage` being [streamed](xref:consuming-chunking#buffered-or-incremental-processing) and not read to the end, is consumed again. With MQTT, the message being processed when its client is disconnected or reconnected may be consumed again as well.
- `ConnectAsync` connects a client that is still being disconnected once it's disconnected, and starts its consumer. If the client is reconnecting, it lets a stopped consumer start once the client is connected again, and cancels a `DisconnectAsync` called in the meantime. An MQTT client that is still trying to reach the broker is initialized already: call `StartAsync` to have its stopped consumer start.
- A consumer stopped right after `ReconnectAsync` stays stopped once the client is connected again, until `StartAsync` is called.
- `ReconnectAsync` does nothing once the client is disconnected, or while it's about to be because of a failed message (e.g. by the [Stop policy](xref:error-policies)): call `ConnectAsync` instead.
- The reconnection requested with `TriggerReconnectAsync` takes place once the messages being processed are completed. It's ignored if the consumer was stopped since the message being processed was consumed. A subscriber that triggers a reconnection and leaves an incomplete batch gets the batch again after each reconnection.

> [!Tip]
> A long-lived worker, such as a background queue, a timer or a lazily created singleton, that is first started by a subscriber counts as a task started by that subscriber, so the calls it makes on behalf of other code don't wait either while that processing is in progress. Start such a worker inside `ExecutionContext.SuppressFlow()` to make its calls behave as those made by any other code:
>
> ```csharp
> using (ExecutionContext.SuppressFlow())
> {
>     _workerTask = Task.Run(ProcessQueueAsync);
> }
> ```

### Managing the Clients from Callbacks and Event Handlers

The [callbacks](xref:broker-callbacks) and the handlers of the events of an <xref:Silverback.Messaging.Broker.IBrokerClient> can connect, disconnect or reconnect the clients too. Start the call without waiting for it, and handle its failure in the task:

```csharp
client.Disconnected.AddHandler(_ =>
{
    using (ExecutionContext.SuppressFlow())
    {
        Task.Run(() => ConnectWhenReadyAsync(client));
    }

    return ValueTask.CompletedTask;
});
```

Without `ExecutionContext.SuppressFlow()` the task counts as part of the handler: as long as the client is being disconnected, a call made by the task returns at once, and its failure is only logged. The clients are disconnected also when the application is stopping: check the `ApplicationStopping` token of the `IHostApplicationLifetime` before connecting them again.

Silverback recognizes most of the calls that would otherwise wait for themselves, and returns without waiting. For example, a handler of `Initializing`, `Disconnecting` or `Disconnected` can call any of these methods on its own client. It can't recognize the following ones, which can block forever:

- A subscriber, a callback registered on its `CancellationToken`, an event handler, or a callback passed to the `Produce` and `RawProduce` methods of the <xref:Silverback.Messaging.Broker.IProducer>, waits for other code that connects, disconnects or reconnects the same client.
- A subscriber stops another consumer, or connects, disconnects or reconnects its client, and waits for it, while the subscribers of that consumer, or the event handlers of its client, do the same with the consumer of the first one. This also applies to the methods that stop or disconnect several consumers at once, such as those of <xref:Silverback.Messaging.Broker.IBrokerClientCollection>.
- A callback registered on the `CancellationToken` of the subscriber waits for its consumer to stop, or for its client to disconnect or reconnect: the consumer waits for the callback to return before it's stopped.
- A handler of `Initializing`, `Disconnecting` or `Disconnected` waits for a later event of its client, for example for a signal set by another handler. A handler of `Initialized` can, but not for the return of the `ConnectAsync` or `ReconnectAsync` call that is waiting for it.
- A Kafka callback invoked while consuming, such as those notifying that the partitions are assigned or revoked, or an <xref:Silverback.Messaging.Broker.Callbacks.IKafkaOffsetCommittedCallback>, waits for its client to connect, disconnect or reconnect.
- An <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> waits without a limit for messages to be processed, for example until a consumer is [caught up](xref:kafka-catch-up): the consumer can be stopped in the meantime, and `DisconnectAsync` of <xref:Silverback.Messaging.Broker.IBrokerClientsConnector> and the application shutdown wait for the callback to return.
- A handler of `Connected`, `Subscribed` or `ConnectionLost` of an MQTT client, or of `Disconnecting` if the broker was never reachable, waits for `StopAsync` (also with `waitUntilStopped: false`) of a consumer whose subscribers produce with that client: until the handler returns, producing fails if the connection was lost, or waits if the broker was never reachable, so a subscriber that keeps trying never completes. The same applies to the callbacks passed to the `Produce` and `RawProduce` methods of the <xref:Silverback.Messaging.Broker.IProducer>, since the next messages are confirmed as produced only once they return.
- With MQTT, a handler of `Initialized` waits for the <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientConnectedCallback> or for the next lost connection, while a handler of `Disconnected` waits for the client to reconnect after a lost connection.

The handlers, and the other code invoked while the client is being connected or disconnected, such as the <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientDisconnectingCallback> or the function that provides the offsets of statically assigned partitions, run on another thread, without the `AsyncLocal` values of the code that called `ConnectAsync` or `DisconnectAsync`.

## Additional Resources

* <xref:producing>
* <xref:consuming>
* <xref:mqtt>
* <xref:kafka-subscription>
* <xref:mqtt-subscription>
* <xref:samples>
