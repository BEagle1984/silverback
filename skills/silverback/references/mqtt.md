# MQTT

Guides: <https://silverback-messaging.net/guides/broker/mqtt.html> (client) and <https://silverback-messaging.net/guides/broker/consuming/mqtt/subscription.html> (consuming)

`IPublisher`, the subscribers, the error policies and the testing helpers work as with Kafka. The configuration differs: a single client both produces and consumes.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient("device-gateway", client => client
            .WithClientId("device-gateway-1")
            .RequestPersistentSession()
            .Produce<DeviceCommand>("commands", endpoint => endpoint
                .ProduceTo(message => $"devices/{message?.DeviceId}/commands")
                .WithAtLeastOnceQoS())
            .Consume<DeviceReading>("readings", endpoint => endpoint
                .ConsumeFrom("devices/+/readings")
                .WithAtLeastOnceQoS()
                .OnError(policy => policy.Retry(3).ThenSkip()))))
    .AddScopedSubscriber<DeviceReadingSubscriber>();
```

- **`ThenSkip` drops the failed message**, which suits readings that are soon superseded. Otherwise, use `ThenMoveTo` ([error policies](consuming.md#error-policies)).
- **The default quality of service is 0**, which can lose messages. Set `WithAtLeastOnceQoS()` on both the producer and the consumer endpoints, unless losing messages is acceptable.
- **The messages published while the client is disconnected are lost**, unless it has a persistent session (`RequestPersistentSession()`), a stable client id and QoS 1 or 2.
- **The client id must be unique per running instance.** The broker disconnects the first client when a second one connects with the same id.
- **Several instances each receive every message.** To share the load, consume from `$share/<group>/<topic>`.
- **The messages are processed one at a time by default.** `EnableParallelProcessing(n)` gives up their order.
- **There are no keys, partitions or offsets**: `SetKafkaKey`, client-side offset storage and Kafka transactions don't apply. The outbox does.
- **Batch processing** needs MQTT 5 and, with QoS 1 or 2, a maximum wait time. The messages of the open batches are unacknowledged, so they must fit in the receive maximum.
- **MQTT 3.1.1 has no headers**: consume a concrete type, and expect the custom and tracing headers to be dropped. MQTT 5 is the default.

The actual topic of a message received through a wildcard is `envelope.Endpoint.RawName`.
