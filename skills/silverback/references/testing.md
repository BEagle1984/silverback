# Testing

Guide: <https://silverback-messaging.net/guides/broker/testing.html>

The `Silverback.Integration.Kafka.Testing` and `Silverback.Integration.MQTT.Testing` packages replace the broker with an in-memory one, which simulates partitions, consumer groups, offsets and sessions. The whole pipeline runs as in production: configuration, serialization, routing, error policies and subscribers.

Keep the application's own configuration and swap only the broker:

```csharp
builder.ConfigureTestServices(services => services
    .ConfigureSilverback()
    .UseMockedKafka()
    .AddIntegrationSpy());
```

When the test builds the service collection itself, register `AddMockedKafka()` in place of `AddKafka()`.

```csharp
IKafkaTestingHelper helper = serviceProvider.GetRequiredService<IKafkaTestingHelper>();
await helper.WaitUntilConnectedAsync();

await publisher.PublishAsync(new OrderExported(42, 100));
await helper.WaitUntilAllMessagesAreConsumedAsync();

IOutboundEnvelope envelope = Assert.Single(helper.Spy.OutboundEnvelopes);
Assert.Single(helper.Spy.InboundEnvelopes);
```

- The processing is asynchronous: always wait with `WaitUntilAllMessagesAreConsumedAsync()` before asserting, rather than with a delay.
- `helper.Spy` records the produced and consumed envelopes. It needs `AddIntegrationSpy()`.
- To simulate a message sent by another application to a consumed topic, use `helper.GetProducerForEndpoint("orders")`, which matches the serialization of the consumer:

```csharp
IProducer producer = helper.GetProducerForEndpoint("orders");
await producer.ProduceAsync(new OrderExported(42, 100));
```

- The mocked Kafka always reads a topic from the beginning when the group has no committed offsets, so a test can't reveal a missing `AutoResetOffsetToEarliest()`.
- `helper.GetTopic("orders")` and `helper.GetConsumerGroup("billing")` expose the content of the topics and the committed offsets. The offsets are committed in the background: call `await helper.WaitUntilAllMessagesAreCommittedAsync()` before asserting them.
- With the outbox, call `await helper.Outbox.PauseWorkerAsync()` before publishing, to check the stored messages with `helper.Outbox.GetMessagesAsync()`, then `await helper.Outbox.ProcessAsync()` to produce them.
- To unit test a subscriber taking an envelope, build it with `new InboundEnvelopeBuilder<OrderExported>().WithMessage(...).Build()`.
