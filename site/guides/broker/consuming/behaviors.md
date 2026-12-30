---
uid: consumer-behaviors
description: "See the default pipeline of behaviors that processes every consumed message, how SortIndex sets the order and how to add your own custom behavior."
---

# Consumer Behaviors Pipeline

Each message consumed by Silverback is processed by a pipeline of behaviors that enable features and cross-cutting concerns. The `SortIndex` property of each behavior determines the order in which they are executed and each behavior must call the next behavior in the pipeline to continue processing.

## Default Behaviors

The following table lists the default behaviors that are executed when consuming a message.

| Name                                                                 | Index | Description                                                                                                                                                       |
| :------------------------------------------------------------------- | ----: | :---------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| <xref:Silverback.Messaging.Diagnostics.ActivityConsumerBehavior>    |   100 | Starts an [Activity](https://docs.microsoft.com/en-us/dotnet/api/system.diagnostics.activity) for the incoming message and extracts tracing information from headers when available. |
| <xref:Silverback.Messaging.Diagnostics.FatalExceptionLoggerConsumerBehavior> |   200 | Logs fatal exceptions thrown while processing the message (used to flag unrecoverable errors and improve observability).                                        |
| <xref:Silverback.Messaging.Headers.CustomHeadersMapperConsumerBehavior> |   300 | Maps message headers to the destination names configured with the custom header mappings.                                                                        |
| <xref:Silverback.Messaging.Consuming.Transaction.TransactionHandlerConsumerBehavior> |   400 | Manages the transaction scope for the message processing, using the configured <xref:Silverback.Messaging.Consuming.Transaction.IConsumerTransactionManager> implementations. |
| <xref:Silverback.Messaging.Consuming.KafkaOffsetStore.KafkaOffsetStoreConsumerBehavior> |   401 | Stores the consumed Kafka offsets to the client side offset store, when one is configured, including the offsets of the messages skipped or moved by the error policies. |
| <xref:Silverback.Messaging.Consuming.MqttBatchChunkingGuardConsumerBehavior> |   490 | Rejects the chunked messages consumed by an MQTT client with batch processing enabled, since chunking can't be combined with batch processing with MQTT. |
| <xref:Silverback.Messaging.Sequences.RawSequencerConsumerBehavior> |   500 | Collects the chunks of the [chunked messages](xref:consuming-chunking). The next behaviors are invoked once for the whole message: when its last chunk is received if the message is [buffered](xref:consuming-chunking#buffered-or-incremental-processing), otherwise with its first chunk. |
| <xref:Silverback.Messaging.Encryption.DecryptorConsumerBehavior>   |   700 | Decrypts the message payload when encryption is enabled on the endpoint.                                                                                       |
| <xref:Silverback.Messaging.BinaryMessages.BinaryMessageHandlerConsumerBehavior> |   800 | Switches to the <xref:Silverback.Messaging.BinaryMessages.BinaryMessageSerializer> when the consumed message implements <xref:Silverback.Messaging.Messages.IBinaryMessage> and handles binary payloads. |
| <xref:Silverback.Messaging.Serialization.DeserializerConsumerBehavior> |   900 | Deserializes the message payload into the target CLR type using the configured <xref:Silverback.Messaging.Serialization.IMessageDeserializer>.                   |
| <xref:Silverback.Messaging.Validation.ValidatorConsumerBehavior>    |   950 | Validates the deserialized message using the configured validation rules and validators.                                                                          |
| <xref:Silverback.Messaging.Headers.HeadersReaderConsumerBehavior>   |  1000 | Reads headers and maps them to message properties decorated with the <xref:Silverback.Messaging.Messages.HeaderAttribute>.                                      |
| <xref:Silverback.Messaging.Consuming.Filter.FilterConsumerBehavior> |  1050 | Applies the filter configured for the endpoint, marking the messages to be skipped (see [Filtering](xref:consuming#filtering)). |
| <xref:Silverback.Messaging.Sequences.SequencerConsumerBehavior>    | 1100 | Uses the available implementations of <xref:Silverback.Messaging.Sequences.ISequenceReader> to assign the messages to a sequence (e.g., a batch or a custom sequence) and pass the resulting message(s) down the pipeline. |
| <xref:Silverback.Messaging.Consuming.PublisherConsumerBehavior>    | 2000 | Publishes the message to the configured message handlers, in-memory subscribers or any other final destinations.                                                  |

## Custom Behaviors

It is possible to add custom behaviors to the consumer pipeline to implement cross-cutting concerns or extend Silverback's processing. A consumer behavior is a class implementing the `IConsumerBehavior` interface. The `HandleAsync` method is invoked for each consumed message, allowing the behavior to modify the envelope, perform side-effects, or short-circuit the pipeline.

```csharp
public class CustomConsumerBehavior : IConsumerBehavior
{
    public int SortIndex => 300;

    public async ValueTask HandleAsync(
        ConsumerPipelineContext context,
        ConsumerBehaviorHandler next,
        CancellationToken cancellationToken)
    {
        // ...

        await next(context, cancellationToken);
    }
}
```

The custom behavior must be registered at startup using the `AddSingletonBrokerBehavior`, or `AddTransientBrokerBehavior` method. The transient behavior will be resolved once per consumer, while the singleton behavior will be shared.

```csharp
services
    .AddSilverback()
    ...
    .AddSingletonBrokerBehavior<CustomConsumerBehavior>();
```

> [!Important]
> A behavior must pass to `next` the same context it received, not a `Clone()` of it: otherwise the message can be logged as dropped and be processed again. To change the message, set the `Envelope` of the context.
>
> A behavior sorted before the <xref:Silverback.Messaging.Sequences.RawSequencerConsumerBehavior> (500) is executed for each single chunk of a [chunked message](xref:consuming-chunking). It must also await the next behavior, and call it at most once per message. Otherwise the chunked messages can be lost or processed incomplete. To retry a failed message, use the [error policies](xref:error-policies) instead.
>
> Use a `SortIndex` lower than the one of the <xref:Silverback.Messaging.Consuming.PublisherConsumerBehavior> (2000), which passes the message to the subscribers. With the same one, a message can be lost if the behavior doesn't call `next` while the consumer is stopping.

A behavior that doesn't call `next` drops the message: the message is skipped, i.e. committed (Kafka) or acknowledged (MQTT) without being processed. It's also logged as a warning (`DroppedMessageSkipped`), unless the consumer is stopping, or the Kafka partition was sought or is being revoked: the message is then consumed again, so a behavior that waits (e.g. a rate limiter) can simply return when it's canceled. A behavior sorted after the <xref:Silverback.Messaging.Sequences.SequencerConsumerBehavior> (1100) is called only for the first message of a batch or custom sequence. If it doesn't call `next`, the batch or sequence ends with that message: the next message starts another batch, while the rest of a custom sequence is usually skipped as incomplete, depending on its <xref:Silverback.Messaging.Sequences.ISequenceReader>. If your behavior drops messages on purpose, lower the level of that event with `WithLogLevels` (see <xref:logging>), or use a [filter](xref:consuming#filtering) instead.

Additional services can be injected into the behavior constructor or resolved from the `ServiceProvider` available on the <xref:Silverback.Messaging.Broker.Behaviors.ConsumerPipelineContext> when a scoped instance is required.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:producer-behaviors> guide
