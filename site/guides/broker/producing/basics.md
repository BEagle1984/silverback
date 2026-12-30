---
uid: producing
description: "Configure Kafka and MQTT producers, publish messages and batches through IPublisher, and route them with functions, resolvers, dynamic topics and filters."
---

# Producing Messages

This guide explains how to configure producers and publish messages to Kafka or MQTT.

## Configure Producers

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>("endpoint1", endpoint => endpoint
                .ProduceTo("my-topic"))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient("my-client", client => client
            .WithClientId("client1")
            .Produce<MyMessage>("endpoint1", endpoint => endpoint
                .ProduceTo("messages/my")
                .WithAtLeastOnceQoS())));
```
***

Use `AddProducer` (Kafka) or `AddClient` (MQTT) to create a producer/client instance. Use `Produce<TMessage>` to associate message types to endpoints. An endpoint usually specifies a destination topic via `ProduceTo`.

> [!Note]
> With MQTT, the same client instance can both produce and consume.

> [!Tip]
> Naming producers/clients and endpoints is optional, but helps with logs and avoids duplicate registration across modules/features.

> [!Tip]
> Underlying client configuration:
> - Kafka: https://docs.confluent.io/current/clients/confluent-kafka-dotnet/api/Confluent.Kafka.html
> - MQTTnet: https://github.com/dotnet/MQTTnet/wiki

## Publish Messages

Once configured, publish messages via <xref:Silverback.Messaging.Publishing.IPublisher>.

```csharp
await _publisher.PublishAsync(new MyMessage { /* ... */ });
```

### Choose the Method

| Scenario | Method |
| :-- | :-- |
| Publish a message | `PublishAsync` |
| Set headers, the Kafka key or other metadata of a single message | [`WrapAndPublishAsync`](#add-metadata-wrapandpublish) |
| Publish many messages, or map a source (e.g. a database query) to messages | [`WrapAndPublishBatchAsync`](#publish-batches-wrapandpublishbatch) |
| Store the messages in the same transaction as your database changes | Any of the above, with the [transactional outbox](xref:outbox) |

> [!Important]
> Use the <xref:Silverback.Messaging.Publishing.IPublisher> rather than the <xref:Silverback.Messaging.Broker.IProducer>, which is the lower level component writing to the broker. Producing directly via the <xref:Silverback.Messaging.Broker.IProducer> requires resolving the producer of each endpoint, and bypasses the outbox and the in-process subscribers (`EnableSubscribing`). It is meant for special cases, such as simulating another application in the tests (see <xref:testing>).

### Add Metadata (WrapAndPublish)

Use `WrapAndPublishAsync` to attach headers and other metadata.

```csharp
await _publisher.WrapAndPublishAsync(
    new MyMessage { /* ... */ },
    envelope => envelope
        .AddHeader("x-priority", 1)
        .AddHeader("x-random", Random.Shared.Next()));
```

Alternatively to the extension methods you can use the <xref:Silverback.Messaging.Publishing.IIntegrationPublisher>. This interface declares the same `WrapAndPublish` methods defined as extensions for the basic <xref:Silverback.Messaging.Publishing.IPublisher>, offering better testability (as you cannot mock extension methods).

### Publish Batches (WrapAndPublishBatch)

Use `WrapAndPublishBatchAsync` to publish multiple messages efficiently. The messages are sent without waiting for the broker to acknowledge each of them, and the method completes when they are all acknowledged. Awaiting `PublishAsync` in a loop waits for each acknowledgment instead, which is about a thousand times slower in our [benchmarks](xref:performance).

```csharp
public Task PublishBatchAsync(IEnumerable<MyMessage> messages) =>
    _publisher.WrapAndPublishBatchAsync(
        messages,
        envelope => envelope
            .AddHeader("x-priority", 1)
            .AddHeader("x-random", Random.Shared.Next()));
```

Some overloads allow mapping from a streaming source.

```csharp
public Task PublishBatchAsync(IAsyncEnumerable<Order> orders) =>
    _publisher.WrapAndPublishBatchAsync(
        orders,
        order => new OrderReceived { OrderNumber = order.Number },
        (envelope, order) => envelope.AddHeader("x-priority", order.Priority));
```

For example, the rows of a database table can be streamed to Kafka without loading them all in memory:

```csharp
public Task ExportOrdersAsync(CancellationToken cancellationToken) =>
    _publisher.WrapAndPublishBatchAsync(
        _dbContext.Orders.AsNoTracking().AsAsyncEnumerable(),
        order => new OrderExported(order.Id, order.Total),
        cancellationToken);
```

The Kafka client buffers up to 100,000 unacknowledged messages by default (see `WithQueueBufferingMaxMessages`) and throws an exception (`Local: Queue full`) beyond that. Split the larger tables into chunks:

```csharp
IAsyncEnumerable<Order> orders = _dbContext.Orders.AsNoTracking().AsAsyncEnumerable();

await foreach (Order[] chunk in orders.Chunk(10_000).WithCancellation(cancellationToken))
{
    await _publisher.WrapAndPublishBatchAsync(
        chunk,
        order => new OrderExported(order.Id, order.Total),
        cancellationToken);
}
```

> [!Note]
> - Call `AsAsyncEnumerable` on the Entity Framework queries. An `IQueryable<T>` is otherwise handled as an `IEnumerable<T>`, and the query runs synchronously.
> - If the messages are routed to multiple endpoints, pass a materialized collection (e.g. a list or an array), since a stream can be read only once.
> - The batch isn't atomic: if a message can't be produced, the method throws, but the other messages might have been produced. Use the [transactional outbox](xref:outbox) or the [Kafka transactions](xref:kafka-transactions) if you need all or nothing.

Alternatively to the extension methods you can use the <xref:Silverback.Messaging.Publishing.IIntegrationPublisher>. This interface declares the same `WrapAndPublishBatch` methods defined as extensions for the basic <xref:Silverback.Messaging.Publishing.IPublisher>, offering better testability (as you cannot mock extension methods).

## Routing

The `Produce<TMessage>` method is used to configure the specified message type to be routed through the producer. The `ProduceTo` method specifies the topic to which the messages should be sent. Each endpoint can be configured with additional settings, such as specific headers or message properties, or a different serialization strategy.

<figure>
	<a href="~/images/diagrams/outbound-routing.svg"><img src="~/images/diagrams/outbound-routing.svg" alt="Outbound routing diagram"/></a>
    <figcaption>The messages are dynamically routed to the appropriate endpoint.</figcaption>
</figure>

By default, Silverback routes the messages based on the message type. However, you can also implement custom routing logic.

> [!Note]  
> Messages published and routed to a producer cannot be subscribed to locally (within the same process) unless the endpoint is explicitly configured with the `EnableSubscribing` method. However, you can still subscribe to the <xref:Silverback.Messaging.Messages.IOutboundEnvelope`1> without `EnableSubscribing`.

### Routing Function

A routing function can be used to determine the endpoint based on the message content or metadata (via <xref:Silverback.Messaging.Messages.IOutboundEnvelope`1>). The function is called for each message and should return the destination topic name.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo(envelope => envelope.Headers.GetValue<int>("x-random") % 2 == 0 ? "my-even" : "my-odd"))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp(...)
        .AddClient(client => client
            .WithClientId("my.client")
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo(envelope => envelope.Headers.GetValue<int>("x-random") % 2 == 0 ? "my/even" : "my/odd"))));
```
***

> [!Tip]
> Several overloads of the `ProduceTo` method let you build the destination topic from the message or the envelope, giving you access to the payload, headers, and broker-specific metadata.

You can also use a format string where only the variable parts are generated.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo(
                    "my-{0}",
                    message => message.Id % 2 == 0 ? new object[] { "even" } : new object[] { "odd" }))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp(...)
        .AddClient(client => client
            .WithClientId("my.client")
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo(
                    "my/{0}",
                    message => message.Id % 2 == 0 ? new object[] { "even" } : new object[] { "odd" }))));
```
***

### Resolver Class

You can also implement routing in a dedicated resolver, resolved via DI (so you can inject services). The resolver must implement:

- <xref:Silverback.Messaging.Producing.EndpointResolvers.IKafkaProducerEndpointResolver`1> (Kafka)
- <xref:Silverback.Messaging.Producing.EndpointResolvers.IMqttProducerEndpointResolver`1> (MQTT)

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .UseEndpointResolver<MyTopicResolver>())));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp(...)
        .AddClient(client => client
            .WithClientId("my.client")
            .Produce<MyMessage>(endpoint => endpoint
                .UseEndpointResolver<MyTopicResolver>())));
```
***

# [Kafka](#tab/kafka)
```csharp
public class MyTopicResolver : IKafkaProducerEndpointResolver<MyMessage>
{
    public TopicPartition GetTopicPartition(IOutboundEnvelope<MyMessage> envelope)
    {
        return new TopicPartition(
            "my-" + envelope.Message.Priority,
            envelope.Headers.GetValue<int>("x-random") % 10);
    }
}
```
# [MQTT](#tab/mqtt)
```csharp
public class MyTopicResolver : IMqttProducerEndpointResolver<MyMessage>
{
    public string GetTopic(IOutboundEnvelope<MyMessage> envelope)
    {
        return "my/" + envelope.Message.Priority;
    }
}
```
***

### Dynamic Routing

If you want to select the destination at publish time (instead of in configuration), enable dynamic routing.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceToDynamicTopic())));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp(...)
        .AddClient(client => client
            .WithClientId("my.client")
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceToDynamicTopic())));
```
***

# [Kafka](#tab/kafka)
```csharp
await _publisher.WrapAndPublishAsync(
    new MyMessage { ... },
    envelope => envelope.SetKafkaDestinationTopic("my-topic"));
```
# [MQTT](#tab/mqtt)
```csharp
await _publisher.WrapAndPublishAsync(
    new MyMessage { ... },
    envelope => envelope.SetMqttDestinationTopic("my/topic"));
```
***

### Kafka Partitioning

For Kafka producers, you can also specify the partition to produce to or influence it using a partitioning key. See <xref:kafka-partitioning>.

### Filtering

You can add a predicate to filter which messages are produced to a given endpoint.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("my-even-messages")
                .Filter(message => message.Number % 2 == 0))
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("my-odd-messages")
                .Filter(message => message.Number % 2 == 1))));
```

For more complex logic, implement an <xref:Silverback.Messaging.Producing.Filter.IOutboundMessageFilter>, which can also be asynchronous. Pass an instance of it to `Filter`, or use `Filter<TFilter>()` to resolve it via DI (so you can inject services).

```csharp
public class MyMessageFilter : IOutboundMessageFilter
{
    private readonly IFeatureFlags _featureFlags;

    public MyMessageFilter(IFeatureFlags featureFlags)
    {
        _featureFlags = featureFlags;
    }

    public async ValueTask<bool> ShouldProduceAsync(IOutboundEnvelope envelope, CancellationToken cancellationToken) =>
        envelope.Message is MyMessage message &&
        await _featureFlags.IsEnabledAsync(message.Feature, cancellationToken).ConfigureAwait(false);
}
```

```csharp
services
    .AddSingleton<MyMessageFilter>()
    .AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers(...)
        .AddProducer(producer => producer
            .Produce<MyMessage>(endpoint => endpoint
                .ProduceTo("my-topic")
                .Filter<MyMessageFilter>())));
```

When using `Filter<TFilter>()`, the filter type must be registered in the service collection. It's resolved for each message from the same scope as the <xref:Silverback.Messaging.Publishing.IPublisher> that published it, or from the root service provider when there's no such scope (e.g. when the message is produced directly via the <xref:Silverback.Messaging.Broker.IProducer> or moved by an error policy). Therefore, prefer a singleton registration. Register the filter as scoped only if all messages are published via an <xref:Silverback.Messaging.Publishing.IPublisher> resolved from a scope, since a scoped service must not be resolved from the root service provider, and avoid transient disposable filters, which the root service provider would keep alive until the application shuts down.

The filter might also be invoked while the caller synchronously waits for the message to be produced, for example when using the synchronous <xref:Silverback.Messaging.Broker.IProducer> or <xref:Silverback.Messaging.Publishing.IPublisher> methods or when publishing a batch. Use `ConfigureAwait(false)` when awaiting and keep the asynchronous work short, to avoid deadlocks and blocked threads.

An endpoint applies a single filter: each `Filter` call replaces the previous one, so combine all conditions in the same filter.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:bus>
- <xref:consuming>
- <xref:samples>
- Other guides in this section for in-depth information about producer features.
