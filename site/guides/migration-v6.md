---
uid: migration-v6
title: Migrating from v5 to v6
description: "Guide to migrate a Silverback v5 application to v6: register the broker callbacks at the global, broker-wide and client level."
---

# Migrating from v5 to v6

> [!Note]
> Silverback 6 is in preview and this guide is still incomplete. The [release notes](xref:releases-600) contain the complete list of the new features and breaking changes.

## Migrate the Broker Callbacks

In v5 every broker callback is registered in the service collection and invoked for all the clients. In v6 it's registered at the level it belongs to: on a single client, on all the clients of a broker, or globally for the events that concern all clients together (see <xref:broker-callbacks>).

The registration methods (`AddSingletonBrokerClientCallback`, `AddScopedBrokerClientCallback` and `AddTransientBrokerClientCallback`) and the `IBrokerClientCallback` interface have been removed. The error policy callbacks didn't change.

# [v5](#tab/v5)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("state-loader", consumer => consumer...)
        .AddConsumer("orders", consumer => consumer...))
    .AddSingletonBrokerClientCallback<StateLoadedCallback>()
    .AddSingletonBrokerClientCallback<KafkaErrorCallback>()
    .AddScopedBrokerClientCallback<StartupCallback>();

public class StateLoadedCallback : IKafkaConsumerCaughtUpCallback
{
    public Task OnConsumerCaughtUpAsync(IKafkaConsumer consumer)
    {
        if (consumer.Name == "state-loader")
            ...
    }
}
```
# [v6](#tab/v6)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options
        .AddKafka(kafka => kafka
            .AddCallback<KafkaErrorCallback>()))    // All the Kafka clients, as in v5
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("state-loader", consumer => consumer
            .AddCallback<StateLoadedCallback>()     // This consumer only
            ...)
        .AddConsumer("orders", consumer => consumer...))
    .AddCallback<StartupCallback>();                // Global

public class StateLoadedCallback : IKafkaConsumerCaughtUpCallback
{
    public Task OnConsumerCaughtUpAsync(KafkaConsumerCaughtUpCallbackContext context)
    {
        ...
    }
}
```
***

### Registrations

To keep the behavior of v5, register the Kafka and MQTT callbacks broker-wide. To invoke a callback for a single client, register it on that client and remove the check on the client name, if any.

| v5 | v6 |
| --- | --- |
| `AddTransientBrokerClientCallback<T>()` | `AddCallback<T>()`, and `services.AddTransient<T>()` if the instance has to be disposed |
| `AddScopedBrokerClientCallback<T>()` | `AddCallback<T>()`, and `services.AddScoped<T>()` if the instance is shared with other services of the scope or has to be disposed |
| `AddSingletonBrokerClientCallback<T>()` | `AddCallback<T>()`, and `services.AddSingleton<T>()` if it keeps a state or has to be disposed |
| `AddSingletonBrokerClientCallback(instance)` | `AddCallback(instance)` |
| `Add*BrokerClientCallback(serviceProvider => ...)` | `AddCallback(serviceProvider => ...)`, which is invoked for each event. The returned handler isn't disposed, unless it's resolved from the `serviceProvider` |
| `Add*BrokerClientCallback(typeof(T))` | `AddCallback(serviceProvider => (IKafkaConsumerCallback)ActivatorUtilities.GetServiceOrCreateInstance(serviceProvider, type))` |

> [!Important]
> `AddCallback<T>()` creates a new instance of the callback for each event, and doesn't dispose it, unless its type is registered in the service collection. **A callback that was registered as singleton and keeps a state loses it, without any error:** register its type as singleton, or pass the instance to `AddCallback`.

> [!Important]
> A class is invoked only for the events of the level it's registered at. **A class implementing callbacks of more than one level (e.g. <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> and <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsAssignedCallback>), registered only once as in v5, doesn't receive the events of the others, without any error:** register it at each level, and its type as singleton if it keeps a state.

A dependency of a callback that can't be resolved doesn't keep the application from starting anymore, except for the <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConfiguredCallback> and the factories, interfaces and abstract classes registered globally, which are invoked during the startup: it's an error each time the event is raised. Register the callback in the service collection as well, to have its dependencies verified at startup (`ValidateOnBuild`).

The callbacks are now invoked in the order they're registered, the broker-wide ones before the ones of the client. `ISorted` isn't considered anymore.

### Interfaces

Each method now receives a single context. The `On...` shortcut can be used instead of implementing the interface.

| Interface | Level | Marker interface | Shortcut | Context |
| --- | --- | --- | --- | --- |
| <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConfiguredCallback> | Global | <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsCallback> | `OnBrokerClientsConfigured` | <xref:Silverback.Messaging.Broker.Callbacks.BrokerClientsConfiguredCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsConnectedCallback> | Global | <xref:Silverback.Messaging.Broker.Callbacks.IBrokerClientsCallback> | `OnBrokerClientsConnected` | <xref:Silverback.Messaging.Broker.Callbacks.BrokerClientsConnectedCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsAssignedCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnPartitionsAssigned` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaPartitionsAssignedCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionsRevokedCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnPartitionsRevoked` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaPartitionsRevokedCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaOffsetCommittedCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnOffsetsCommitted` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaOffsetCommittedCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaPartitionEofCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnEndOfPartitionReached` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaPartitionEofCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCaughtUpCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnCaughtUp` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaConsumerCaughtUpCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerErrorCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnClientError` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaConsumerErrorCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerLogCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnLog` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaConsumerLogCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerStatisticsCallback> | Kafka consumer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaConsumerCallback> | `OnStatistics` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaConsumerStatisticsCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerLogCallback> | Kafka producer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerCallback> | `OnLog` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaProducerLogCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerStatisticsCallback> | Kafka producer | <xref:Silverback.Messaging.Broker.Callbacks.IKafkaProducerCallback> | `OnStatistics` | <xref:Silverback.Messaging.Broker.Callbacks.KafkaProducerStatisticsCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientConnectedCallback> | MQTT client | <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientCallback> | `OnConnected` | <xref:Silverback.Messaging.Broker.Callbacks.MqttClientConnectedCallbackContext> |
| <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientDisconnectingCallback> | MQTT client | <xref:Silverback.Messaging.Broker.Callbacks.IMqttClientCallback> | `OnDisconnecting` | <xref:Silverback.Messaging.Broker.Callbacks.MqttClientDisconnectingCallbackContext> |

The callbacks of the consumer, of the producer and of the MQTT client can all be registered broker-wide too, where the shortcuts of the log and of the statistics are named `OnConsumerLog`, `OnConsumerStatistics`, `OnProducerLog` and `OnProducerStatistics`.

Some methods need more than a new signature:

- `OnPartitionsAssigned` doesn't return the offsets anymore: set `Offsets` in the context, or leave it unchanged instead of returning `null`.
- `OnConsumerError`, `OnConsumerLog` and `OnProducerLog` don't return `true` anymore when they handled the event: set `Handled` to `true` in the context. The remaining callbacks are still invoked, and can check or change it.
- `OnEndOfTopicPartitionReached` and `OnOffsetsCommitted` are now asynchronous: `OnEndOfTopicPartitionReachedAsync` and `OnOffsetsCommittedAsync`.
- The producer callbacks receive a <xref:Silverback.Messaging.Broker.Callbacks.KafkaProducerClientInfo> instead of the `IConfluentProducerWrapper`, and the MQTT callbacks a <xref:Silverback.Messaging.Broker.Callbacks.MqttClientInfo> instead of the `MqttClientConfiguration`, which is now its `Configuration` property.
- `OnBrokerClientsConnectedAsync` receives a `CancellationToken` that is canceled when the application is stopping: pass it to the calls that can take long, such as publishing to an MQTT broker, or the application can't stop until they complete.
