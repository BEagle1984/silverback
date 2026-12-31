---
uid: error-policies
description: "Handle consumer failures with the stop, skip, retry and move error policies, chain them together and understand the caveats with batches and Kafka."
---

# Error Handling Policies

When a subscriber throws while processing a consumed message, or the message cannot be deserialized, decrypted or validated, Silverback applies the error policy configured for the consumer endpoint. Error policies let you retry the processing, skip the message, move it to another topic, or stop the consumer.

This guide covers the built-in policies, how to combine them, and the caveats to be aware of.

> [!Note]
> Stopping the consumer (e.g. when the application shuts down), or [seeking its Kafka partition](xref:kafka-subscription#pause-resume-and-seek) (any partition, with `ProcessAllPartitionsTogether`), cancels the `CancellationToken` passed to the subscribers. If a subscriber throws an `OperationCanceledException` because of that cancellation, the error policies aren't applied: the message is rolled back, without being committed (Kafka) or acknowledged (MQTT), to be consumed again (unless its partition was sought past it). The same applies to an `OperationCanceledException` thrown while the Kafka partition (any partition, with `ProcessAllPartitionsTogether`) is being revoked or after it was lost, or while its messages (with MQTT, the ones of the same processing channel) are being rolled back because of another failure, although the token isn't canceled then, unless the message was already committed (see [Commit Failures](#commit-failures)). An `AggregateException` that contains nothing else (e.g. because multiple subscribers invoked in parallel were canceled) counts as an `OperationCanceledException`. Any other `OperationCanceledException` (e.g. a timed out HTTP request) is handled by the error policies like any other exception, but not if it's thrown once the consumer is stopping or the partition was sought, since its cause can't be told then.

## Default Behavior

If no error policy is configured, the <xref:Silverback.Messaging.Consuming.ErrorHandling.StopConsumerErrorPolicy> is applied: the exception is logged and the consumer is stopped and disconnected. The failed message isn't committed (Kafka) or acknowledged (MQTT), so it will be consumed again once the consumer is restarted.

This is a safe default, because no message is ever lost, but a single faulty message (a so-called *poison message*) will block the consumer until the issue is fixed. In most cases you will want to configure an explicit policy.

If the consumer is stopped, or stopped and started again, while a message is still being processed, a later failure of that message doesn't stop the consumer or disconnect its client. The same applies once the client noticed that the connection was lost, or reconnected. A failed MQTT [acknowledgment](xref:mqtt-subscription#acknowledgments) isn't a failure of the message: the client reconnects, also if the consumer is stopped.

## Configure a Policy

The error policy is configured per endpoint, using `OnError`.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("my-group")
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .OnError(policy => policy.Retry(3).ThenSkip()))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient("my-client", client => client
            .WithClientId("client1")
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("messages/my")
                .WithAtLeastOnceQoS()
                .OnError(policy => policy.Retry(3).ThenSkip()))));
```
***

The `OnError` method accepts either a builder action (receiving an <xref:Silverback.Messaging.Configuration.IErrorPolicyBuilder>) or an <xref:Silverback.Messaging.Consuming.ErrorHandling.IErrorPolicy> instance (see [Custom Policies](#custom-policies)).

## Built-in Policies

| Policy | Builder method | Effect |
|---|---|---|
| <xref:Silverback.Messaging.Consuming.ErrorHandling.StopConsumerErrorPolicy> | `Stop()` | Stops the consumer (default). The message isn't committed. |
| <xref:Silverback.Messaging.Consuming.ErrorHandling.SkipMessageErrorPolicy> | `Skip()` | Logs the error, ignores the message and commits it, so that the consumer can proceed with the next one. |
| <xref:Silverback.Messaging.Consuming.ErrorHandling.RetryErrorPolicy> | `Retry()` | Rolls back and processes the same message again, optionally after a delay. |
| <xref:Silverback.Messaging.Consuming.ErrorHandling.MoveMessageErrorPolicy> | `MoveTo(...)` | Produces the failed message to another endpoint (or to the end of the same topic) and commits it. |

### Stop

```csharp
.OnError(policy => policy.Stop())
```

Explicitly configuring `Stop()` is only useful as the last element of a chain, or in combination with the [apply rules](#apply-rules) to stop the consumer only for specific exceptions.

### Skip

```csharp
.OnError(policy => policy.Skip())
```

> [!Warning]
> The skipped message is lost. Combine `Skip()` with logging or with the [callbacks](#callbacks) if you need to keep track of the skipped messages, or use `MoveTo` to park them in a dead letter topic instead.

### Retry

```csharp
.OnError(policy => policy.Retry(5))
```

The retries count specifies how many times the processing will be retried; `Retry(5)` results in up to 6 processing attempts in total. You can alternatively specify the count with `WithMaxRetries`:

```csharp
.OnError(policy => policy.Retry(retryPolicy => retryPolicy.WithMaxRetries(5)))
```

> [!Important]
> `Retry()` without a retries count retries indefinitely, until the processing succeeds.

If the processing still fails after the last retry, the next policy in the chain is applied. If there is no next policy, the consumer is stopped.

#### Retry Delay

By default, the message is retried immediately. Use one of the following methods of the <xref:Silverback.Messaging.Configuration.RetryErrorPolicyBuilder> to delay the retries:

- `WithInterval(TimeSpan interval)`: waits a fixed interval before each retry.
- `WithIncrementalDelay(TimeSpan initialDelay, TimeSpan delayIncrement, TimeSpan? maxDelay = null)`: waits the initial delay before the first retry and adds the increment at each subsequent retry, optionally capping the delay to `maxDelay`.
- `WithExponentialDelay(TimeSpan initialDelay, double delayFactor, TimeSpan? maxDelay = null)`: waits the initial delay before the first retry and multiplies it by the factor at each subsequent retry, optionally capping the delay to `maxDelay`.

```csharp
.OnError(policy => policy
    .Retry(3, retryPolicy => retryPolicy.WithInterval(TimeSpan.FromSeconds(1)))
    .ThenSkip())
```

```csharp
.OnError(policy => policy
    .Retry(10, retryPolicy => retryPolicy
        .WithExponentialDelay(
            TimeSpan.FromMilliseconds(100),
            2,
            TimeSpan.FromSeconds(30)))
    .ThenMoveTo("my-topic-dlq"))
```

In this example, the retries are delayed by 100 milliseconds, 200 milliseconds, 400 milliseconds and so on, up to 30 seconds.

> [!Important]
> The delay is applied in-process, while the consumer holds on to the failed message: no further message is processed from the same partition (Kafka) or by the same processing channel (MQTT) in the meantime. Long delays can therefore cause broker timeouts. See [Kafka Considerations](#kafka-considerations) and [MQTT Considerations](#mqtt-considerations). The delay is interrupted when the consumer is stopped or disconnected, or the partition (any partition, with `ProcessAllPartitionsTogether`) is revoked, lost or [sought](xref:kafka-subscription#pause-resume-and-seek): the message is then consumed again afterwards, unless its partition was sought past it, instead of being retried (with MQTT, after a disconnection only with QoS 1 or 2 and a persistent session).

### Move

The `MoveTo` policy produces the failed message to another endpoint and then commits it, so that the consumer can proceed. A typical use case is a *dead letter* topic, where the failed messages are parked for later analysis or reprocessing.

The endpoint name can be either the name of a topic or the friendly name of an endpoint configured in a producer. In both cases a producer endpoint must be configured: Silverback uses that producer (and its configuration, including the serializer) to produce the moved message.

# [Kafka](#tab/kafka)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddProducer("producer1", producer => producer
            .Produce<MyMessage>("dead-letter", endpoint => endpoint
                .ProduceTo("my-topic-dlq")))
        .AddConsumer("consumer1", consumer => consumer
            .WithGroupId("my-group")
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .OnError(policy => policy
                    .Retry(3)
                    .ThenMoveTo("dead-letter")))));
```
# [MQTT](#tab/mqtt)
```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddMqtt())
    .AddMqttClients(clients => clients
        .ConnectViaTcp("localhost")
        .AddClient("my-client", client => client
            .WithClientId("client1")
            .Produce<MyMessage>("dead-letter", endpoint => endpoint
                .ProduceTo("messages/my/dlq")
                .WithAtLeastOnceQoS())
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("messages/my")
                .WithAtLeastOnceQoS()
                .OnError(policy => policy
                    .Retry(3)
                    .ThenMoveTo("dead-letter")))));
```
***

> [!Note]
> If the moved message was successfully deserialized, the deserialized message is serialized again by the destination producer. Otherwise (for example, if the deserialization failed), the raw message is moved as-is. The original headers are preserved, except the chunk headers of a complete message, which the target endpoint sets again if it enables chunking. When moving to an MQTT endpoint with chunking, the messages with the same key must not be moved at the same time (see the MQTT notes of <xref:consuming-chunking>).

#### Transform the Moved Message

Use `Transform` to modify the outbound envelope before it is produced, for example to add some headers. An overload also receives the exception.

```csharp
.OnError(policy => policy
    .MoveTo(
        "dead-letter",
        movePolicy => movePolicy
            .Transform((envelope, exception) => envelope?.AddOrReplaceHeader("x-error-message", exception.Message))))
```

#### Move to the Same Topic

Moving the message to the end of the same topic is a way to retry it later without blocking the consumption of the subsequent messages. In this case, limit the number of attempts with `WithMaxRetries`, otherwise a message that keeps failing will be moved over and over.

```csharp
.OnError(policy => policy
    .MoveTo(
        "my-topic",
        movePolicy => movePolicy.WithMaxRetries(10))
    .ThenSkip())
```

The failed attempts count travels with the moved message in the `x-failed-attempts` header (see [Failed Attempts Header](#failed-attempts-header)), allowing Silverback to keep counting when the message is consumed again.

> [!Warning]
> Moving the message breaks the ordering guarantees: the moved message will be processed after the messages that were already in the destination topic.

#### Kafka Headers Added to the Moved Message

When moving a message consumed from Kafka, Silverback adds some headers describing the source of the message and the failure:

| Header | Content |
|---|---|
| `x-source-topic` | The topic the message was consumed from. |
| `x-source-partition` | The source partition. |
| `x-source-offset` | The source offset. |
| `x-source-timestamp` | The timestamp of the source message. |
| `x-source-consumer-group-id` | The consumer group id. |
| `x-failure-reason` | The type of the innermost exception and its source. |

The header names are defined in <xref:Silverback.Messaging.Messages.KafkaMessageHeaders> and <xref:Silverback.Messaging.Messages.DefaultMessageHeaders>. See also <xref:default-headers>.

## Chaining Policies

Policies can be chained to define an escalation path. Start the chain with one of the `IErrorPolicyBuilder` methods (`Stop`, `Skip`, `Retry`, `MoveTo`) and continue with the corresponding `Then*` methods (`ThenStop`, `ThenSkip`, `ThenRetry`, `ThenMoveTo`).

```csharp
.OnError(policy => policy
    .Retry(3, retryPolicy => retryPolicy.WithInterval(TimeSpan.FromSeconds(1)))
    .ThenRetry(5, retryPolicy => retryPolicy.WithInterval(TimeSpan.FromSeconds(30)))
    .ThenMoveTo("dead-letter"))
```

<figure>
	<a href="~/images/diagrams/error-policies-chain.svg"><img src="~/images/diagrams/error-policies-chain.svg" alt="Chained error policies"/></a>
    <figcaption>The failed message is retried with escalating intervals and finally moved to the dead-letter topic.</figcaption>
</figure>

The policies are evaluated in order, each time the processing fails, and the first policy that can handle the error is applied. A policy is skipped if:

- its maximum number of attempts (`Retry(n)`, `WithMaxRetries(n)`) has been exceeded;
- the exception doesn't match its [apply rules](#apply-rules);
- the policy can't handle the message (for example, `MoveTo` can't move a [sequence](#batches-chunking-and-sequences)).

The maximum attempts of the chained policies are cumulative. In the example above, the first policy handles the first 3 failures, the second policy the next 5, and the message is moved after the ninth failed attempt.

> [!Important]
> If none of the policies in the chain can handle the error, the exception is rethrown and the consumer is stopped, exactly as with the default policy. End the chain with `Skip`, `MoveTo` (without a limit), or an unlimited `Retry` if the consumer must never stop.

## Failed Attempts Header

Each time the processing fails, the consumer increments the failed attempts counter of the message and stores it in the `x-failed-attempts` header of the inbound envelope (<xref:Silverback.Messaging.Messages.DefaultMessageHeaders>.`FailedAttempts`). The error policies use this value to determine whether their maximum attempts have been reached, and the retry policy to compute the delay.

The counter is kept in memory by the consumer, using the header value as the starting point. Because of this:

- when a message is moved with `MoveTo`, the header is produced along with it and the count continues when the message is consumed again;
- the in-memory count isn't persisted: after a restart, a message that wasn't moved starts counting from zero again.

> [!Note]
> MQTT 3.1.1 doesn't support headers, so the `x-failed-attempts` header can't be transferred with the moved message. For this reason, Silverback rejects a configuration that sets a maximum number of attempts on a policy other than `Retry` when using MQTT 3.1.1. See <xref:mqtt>.

## Apply Rules

By default, a policy is applied to any exception. Use the methods inherited from <xref:Silverback.Messaging.Configuration.ErrorPolicyBaseBuilder`1> to restrict it:

- `ApplyTo<TException>()` / `ApplyTo(Type exceptionType)`: applies the policy only to the specified exception types (and their subclasses). Can be called multiple times.
- `Exclude<TException>()` / `Exclude(Type exceptionType)`: never applies the policy to the specified exception types (and their subclasses). Can be called multiple times.
- `ApplyWhen(Func<IInboundEnvelope, bool>)` / `ApplyWhen(Func<IInboundEnvelope, Exception, bool>)`: applies the policy only when the custom function returns `true`.

```csharp
.OnError(policy => policy
    .Retry(5, retryPolicy => retryPolicy
        .ApplyTo<TimeoutException>()
        .ApplyTo<HttpRequestException>()
        .WithIncrementalDelay(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)))
    .ThenMoveTo(
        "dead-letter",
        movePolicy => movePolicy
            .Exclude<MyFatalException>()
            .ApplyWhen((envelope, exception) => !envelope.Headers.Contains("x-do-not-move")))
    .ThenStop())
```

In this example, only the transient errors are retried; all other errors (and the transient errors still failing after 5 retries) cause the message to be moved, unless it's a `MyFatalException` or the message carries the `x-do-not-move` header, in which case the consumer is stopped.

> [!Note]
> The `ApplyWhen` function and the [callbacks](#callbacks) receive the <xref:Silverback.Messaging.Messages.IInboundEnvelope>. Check its <xref:Silverback.Messaging.Messages.IInboundEnvelope.IsDeserialized> property before using the `Message`: if the error occurred before or during the deserialization, `IsDeserialized` is `false`, the `Message` is `null` and only the `RawMessage` is available.

## Callbacks

You can execute custom code when a policy is about to be applied, for example to store the skipped messages, raise an alert or collect metrics. Implement one or more of the following interfaces and register the class with `AddSingletonErrorPolicyCallback`, `AddScopedErrorPolicyCallback` or `AddTransientErrorPolicyCallback`.

- <xref:Silverback.Messaging.Consuming.ErrorHandling.ISkipMessageErrorPolicyCallback>\
  Invoked when a message is about to be skipped.
- <xref:Silverback.Messaging.Consuming.ErrorHandling.IRetryErrorPolicyCallback>\
  Invoked when a message is about to be retried.
- <xref:Silverback.Messaging.Consuming.ErrorHandling.IMoveMessageErrorPolicyCallback>\
  Invoked when a message is about to be moved.
- <xref:Silverback.Messaging.Consuming.ErrorHandling.IStopConsumerErrorPolicyCallback>\
  Invoked when the consumer is about to be stopped because of an error, either by the `Stop` policy or because no policy could handle the error (e.g. after the last retry of a `Retry` policy not followed by any other policy).

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(...)
    .AddScopedErrorPolicyCallback<SkippedMessagesTracker>();
```

```csharp
public class SkippedMessagesTracker : ISkipMessageErrorPolicyCallback
{
    private readonly IDeadLetterStore _store;

    public SkippedMessagesTracker(IDeadLetterStore store)
    {
        _store = store;
    }

    public Task OnSkippingMessageAsync(IInboundEnvelope envelope, Exception exception)
    {
        if (envelope.Endpoint.RawName != "orders")
            return Task.CompletedTask;

        return _store.SaveAsync(envelope, exception);
    }
}
```

The callbacks receive the envelope and the exception that caused the policy to be applied. Since they are invoked for all consumers, use the envelope (e.g. the endpoint or the message type) to decide whether to act.

The callbacks are invoked before the policy is applied: for example, before the skipped message is committed or before the message is moved. If a callback throws, the policy isn't applied, the message isn't committed and the consumer stops, so that the message will be consumed again once the consumer is restarted.

The <xref:Silverback.Messaging.Consuming.ErrorHandling.IStopConsumerErrorPolicyCallback> is invoked whenever the error handling results in the consumer being stopped, even without an explicit `ThenStop()`. It's also invoked when the error handling itself fails, for example because another callback throws or the message can't be moved; in that case, an exception thrown by the stop callback is logged but doesn't replace the original one. The callback is invoked even if the consumer was stopped in the meantime, and the failure therefore doesn't stop it.

### Publish Events (Obsolete)

The `Publish` method, used to publish a message to the internal <xref:bus> when the policy is applied, is obsolete and will be removed in the next major version. Use a callback instead, injecting the <xref:Silverback.Messaging.Publishing.IPublisher> if you need to publish a message:

```csharp
public class SkippedMessagesNotifier : ISkipMessageErrorPolicyCallback
{
    private readonly IPublisher _publisher;

    public SkippedMessagesNotifier(IPublisher publisher)
    {
        _publisher = publisher;
    }

    public Task OnSkippingMessageAsync(IInboundEnvelope envelope, Exception exception) =>
        _publisher.PublishAsync(new ProcessingFailedEvent(envelope, exception));
}
```

Note that the message passed to `Publish` was published after the policy had been applied, while the callbacks are invoked before it.

## Commit Failures

If committing the consumed message fails (e.g., a handler of the <xref:Silverback.Messaging.Consuming.Transaction.IConsumerTransactionManager.Committing> event throws), the error policy is applied as when the subscriber throws: `Retry` processes the message again, `Skip` skips it, `MoveTo` moves it and `Stop` rolls it back and stops the consumer.

If the commit failed after the consumer was committed (e.g., a handler of the <xref:Silverback.Messaging.Consuming.Transaction.IConsumerTransactionManager.Committed> event throws), the message was already processed and committed and can't be rolled back anymore. Since `Retry`, `Skip` and `MoveTo` all require rolling back the message, the error policies aren't applied and the consumer is stopped, whatever policy is configured: the error is logged, the <xref:Silverback.Messaging.Consuming.ErrorHandling.IStopConsumerErrorPolicyCallback> callbacks are invoked and the client is disconnected, as when `Stop` applies. The callbacks of the other policies aren't invoked, and the committed message isn't processed again when the consumer is restarted.

With Kafka, the offsets are sent to the broker in the background, after the message is committed. If that fails, or an <xref:Silverback.Messaging.Broker.Callbacks.IKafkaOffsetCommittedCallback> throws, the error policies aren't applied and the error is logged. The offsets that couldn't be committed are part of the next commit, and the messages can be consumed again if the application crashes before it.

## Batches, Chunking and Sequences

When the consumed messages are part of a sequence (a batch, a chunked message, etc.), the error policy is applied to the whole sequence:

- **Batch processing** (<xref:batch-processing>): if the subscriber throws, the whole batch is rolled back. `Retry` processes the whole batch again, and `Skip` skips all the messages in the batch.
- **Commit failures**: if committing a sequence fails, the error policy is applied as for a single message (see [Commit Failures](#commit-failures)), also when the subscriber stopped enumerating the sequence early (e.g., leaving the batch with a `break`): `Retry` processes the sequence again, `Skip` skips it and `Stop` rolls it back and stops the consumer. If the commit failed after the consumer was committed, the sequence can't be rolled back anymore: as for a single message, the error policies aren't applied and the consumer is stopped, whatever policy is configured, invoking only the <xref:Silverback.Messaging.Consuming.ErrorHandling.IStopConsumerErrorPolicyCallback> callbacks, and the committed sequence isn't processed again when the consumer is restarted.
- **Chunking** (<xref:consuming-chunking>): all chunks belonging to the same message are retried or skipped together. The policies aren't applied to an incomplete message, which is [discarded](xref:consuming-chunking#interleaved-or-missing-chunks) with a warning. The chunks rejected by an MQTT client with batch processing are instead handled one by one, since chunking can't be combined with batch processing with MQTT.
- **MoveTo** can't move a sequence: the policy logs a warning and is skipped, falling back to the next policy in the chain (or stopping the consumer, if there is none). Don't rely on `MoveTo` with batch processing, nor with the chunked messages that are [processed incrementally](xref:consuming-chunking#buffered-or-incremental-processing); use `Skip` with a [callback](#callbacks) instead.
- **MoveTo** moves a [buffered](xref:consuming-chunking#buffered-or-incremental-processing) chunked message as a single message, which is chunked again according to the settings of the target endpoint: enable chunking on it, unless the target accepts messages that large. The consumer is stopped if the message can't be moved.

> [!Warning]
> Error policies aren't supported when streaming is enabled via `AllowStreaming()` (see [Streaming](xref:batch-processing#streaming)). Silverback rejects any policy other than the default stop policy in that case.

## Kafka Considerations

The Kafka consumer polls the broker in a background loop, which pushes the consumed messages into a bounded buffer per partition (see `LimitBackpressure` in <xref:consuming>). While a message is being retried, the partition doesn't advance; once the buffer is full, the loop waits and stops polling.

If no poll occurs within `max.poll.interval.ms` (5 minutes by default), the consumer is considered failed and is removed from the group, triggering a rebalance. When using long retry delays or many retries, make sure the total time spent retrying stays below that threshold, or increase it:

```csharp
.AddConsumer("consumer1", consumer => consumer
    .WithGroupId("my-group")
    .WithMaxPollIntervalMs(600000)
    .Consume<MyMessage>("endpoint1", endpoint => endpoint
        .ConsumeFrom("my-topic")
        .OnError(policy => policy
            .Retry(5, retryPolicy => retryPolicy.WithInterval(TimeSpan.FromMinutes(1)))
            .ThenSkip())))
```

Other things to consider:

- Partitions are processed independently by default, so a retry only blocks the affected partition. With `ProcessAllPartitionsTogether()` a retry blocks the consumption of all partitions.
- Since a rollback seeks back to the failed offset, the messages already buffered for that partition are consumed again after the retry.
- The messages of a partition are consumed again, after a retry, a restart or a rebalance, only once the subscribers still processing them returned (or the messages of any partition, with `ProcessAllPartitionsTogether()`). The same applies when the partition is sought. A rebalance waits for them as well before releasing the partition (unless the partition is lost, e.g. after a session timeout), so a subscriber that takes longer than `max.poll.interval.ms` causes the consumer to be removed from the group. A stop of the consumer and a seek cancel the `CancellationToken` of the subscribers, and a rebalance interrupts the enumeration of the open batches and streams: don't swallow these cancellations to continue processing.
- For long-lasting failures, prefer moving the message to a retry or dead letter topic over long in-process retries.

## MQTT Considerations

MQTT can't re-read messages from the broker: the retry policy reprocesses the message that is held locally, and the message is acknowledged only after it has been successfully processed, skipped or moved. The error policies aren't applied when the acknowledgment itself fails: the client reconnects (see [Acknowledgments](xref:mqtt-subscription#acknowledgments)).

- While a message is being retried, the processing channel it belongs to is blocked. With the default sequential processing, this means that the whole client stops processing messages. With parallel processing, the other channels keep processing only until the buffer of the blocked channel is full, since the messages are distributed round-robin; consider `EnableParallelProcessing` (see [Parallel Processing and Backpressure](xref:mqtt-subscription#parallel-processing-and-backpressure)).
- A retry affects all the endpoints of the client: the open batches and streams of the same processing channel are interrupted, and their messages that aren't acknowledged yet are consumed again, in the order they were received.
- The messages are consumed again, after a retry, a restart or a reconnection, only once the subscribers still processing the messages of the same channel returned. The client waits for the subscribers of all the channels before disconnecting or reconnecting, also when the connection was lost. A stop of the consumer or a disconnection cancels the `CancellationToken` of the subscribers: don't swallow the cancellation to continue processing.
- The broker only delivers a limited number of unacknowledged QoS 1/2 messages (*Receive Maximum*, configurable via `LimitUnacknowledgedPublications`), and the messages received after the failed one aren't acknowledged before it, even if they are already processed. New messages can therefore stop flowing until the failed message is acknowledged.
- If the client disconnects while retrying, the failed message and the ones received after it, which aren't acknowledged yet, are redelivered by the broker only if a persistent session and QoS 1 or 2 are used.
- With MQTT 3.1.1, headers aren't supported, so the failed attempts count can't be transferred with moved messages (see [Failed Attempts Header](#failed-attempts-header)).

## Custom Policies

The [built-in policies](#built-in-policies), combined in a [chain](#chaining-policies) and restricted with the [apply rules](#apply-rules), are meant to cover all needs. To run your own code when an error occurs (e.g. to store the failed message, raise an alert or publish an event), use the [callbacks](#callbacks) instead of writing a policy.

If that's really not enough, `OnError` also accepts your own implementation of <xref:Silverback.Messaging.Consuming.ErrorHandling.IErrorPolicy>:

- It replaces the whole chain for that endpoint, and can't be added to the chain configured with the builder.
- When it handles the error (returns `true`), it must have completed the consumer transaction via the <xref:Silverback.Messaging.Consuming.Transaction.IConsumerTransactionManager>, for single messages, batches and chunked messages alike, also when the consumer is stopping. If it returns `false` or throws, Silverback rolls the transaction back without committing and stops the consumer.
- The skip, retry and move callbacks aren't invoked. The <xref:Silverback.Messaging.Consuming.ErrorHandling.IStopConsumerErrorPolicyCallback> still is, when the error isn't handled or the policy throws.

> [!Warning]
> Writing a policy that behaves correctly in all these cases requires a good knowledge of the Silverback internals. The types involved are public but considered an advanced extension point: they aren't as stable as the rest of the public API and might change in any release, minor ones included. Test your policy again after each update.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:consuming>
- <xref:batch-processing>
- <xref:consuming-chunking>
- <xref:consuming-validation>
- <xref:default-headers>
- <xref:mqtt>
- <xref:mqtt-subscription>
