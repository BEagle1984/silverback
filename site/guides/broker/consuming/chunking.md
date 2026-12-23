---
uid: consuming-chunking
description: "Consume chunked messages in Silverback: the consumer automatically reassembles the chunks split by the producer before delivering them to subscribers."
---

# Consuming Chunked Messages

When messages are split into smaller parts (chunks) by the producer, the consumer is responsible for reassembling them into the original message before delivering it to the subscribers. Silverback handles chunked messages automatically, so in most cases you don't need to write any special consumer-side logic (if the messages are produced using Silverback or another framework that adds compatible headers).

<figure>
	<a href="~/images/diagrams/chunk-basic.svg"><img src="~/images/diagrams/chunk-basic.svg" alt="Chunking diagram" /></a>
    <figcaption>The messages are being split into small chunks and reassembled on the consumer side.</figcaption>
</figure>

## Consumer Configuration

No special configuration is required on the consumer to support chunked messages.

> [!Note]
> All chunks belonging to the same message are acknowledged/committed at once, when the full message has been reassembled and processed by the subscriber. Similarly, when an exception is thrown, the error policy is applied to all chunks.
>
> With Kafka, if the subscriber of a <xref:Silverback.Messaging.Messages.BinaryMessage> returns without reading its `Content` to the end while the consumer is stopping, the message isn't committed and is consumed again. With MQTT it's acknowledged, like a message that isn't chunked.

With MQTT, the chunks are collected in memory and the message is processed once the last one is received, exactly like a message that isn't chunked: plan the memory for the whole content of the messages, also when consuming a <xref:Silverback.Messaging.Messages.BinaryMessage>. A message takes at least twice its size while it's being received, and can't exceed 2 GB. With Kafka, the `Content` of a <xref:Silverback.Messaging.Messages.BinaryMessage> is instead streamed to the subscriber while its chunks are received.

> [!Important]
> The chunks belonging to the same message are expected in strict order. When using Kafka, they must also be in the same partition, with no other message in between, and the partitions must be processed independently (the default): chunking isn't supported with `ProcessAllPartitionsTogether`, since the chunks would be interleaved with the messages of the other partitions (see [Interleaved or Missing Chunks](#interleaved-or-missing-chunks)).

> [!Important]
> **MQTT Notes**
>
> - Chunking requires MQTT 5.
> - Other messages can be received between the chunks, also the chunks of other messages of the same topic. The chunks are matched by topic and `x-chunk-message-id` header, which Silverback sets automatically. If the message key header is [renamed](xref:default-headers#customizing-default-header-names), the chunks carry that header instead and are matched by it. A client that doesn't use Silverback must set `x-chunk-message-id` to the same value on all the chunks of a message, and to a different one for each message.
> - The [MoveTo](xref:error-policies) policy uses the key of the moved message (e.g. its Kafka key) as `x-chunk-message-id`. Don't move messages with the same key to the same topic at the same time, for example from multiple partitions: their chunks are mixed up and the messages are lost or delivered with the wrong content.
> - Don't consume the chunked messages through a shared subscription, which spreads the chunks across the consumers.
> - Chunking can't be combined with batch processing (see <xref:batch-processing>). A client with batch processing rejects each chunk with a <xref:Silverback.Messaging.Sequences.SequenceException>, which the error policy of the endpoint handles separately for each chunk (e.g. skipping the chunks, with a [callback](xref:error-policies#callbacks) to keep track of them). The messages fitting in a single chunk aren't affected.
> - With QoS 1 or 2, the broker stops delivering when too many messages are waiting for acknowledgment, and the chunks are acknowledged only once their message is processed or discarded. The chunks of all the messages that the client receives at the same time, including the duplicated ones, must therefore not exceed its `ReceiveMaximum` (see `LimitUnacknowledgedPublications` in [Other Connection Settings](xref:mqtt#other-connection-settings)) and the limit enforced by the broker. Otherwise, or if an incomplete message holds back too many chunks, the client stalls until the [chunk timeout](#timeout) elapses and the incomplete messages are discarded.
> - With QoS 0 nothing limits the incomplete messages, not even `LimitBackpressure`: each one is kept in memory until the [chunk timeout](#timeout) elapses. Use a shorter timeout if the publishers can be interrupted or the chunks can be lost.
> - The chunks of the incomplete messages aren't acknowledged when the consumer stops or the connection is lost. When the consumer is started again on the same connection, the messages are collected again from their first chunk. After a lost connection, the broker delivers the chunks again only with a persistent session and QoS 1 or 2, like any other unacknowledged message.
> - <xref:Silverback.Testing.ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(System.String[])> (see <xref:testing>) doesn't complete and times out while a message is incomplete, since its chunks aren't acknowledged.
> - The [custom behaviors](xref:consumer-behaviors#custom-behaviors) sorted before the raw sequencer are executed for each chunk and must follow some rules.

## Timeout

An incomplete message is discarded, logging a warning, when its next chunk isn't received within 30 minutes. Use `WithChunkTimeout` to change the timeout of an endpoint:

```csharp
.Consume<MyMessage>(endpoint => endpoint
    .ConsumeFrom("my-topic")
    .WithChunkTimeout(TimeSpan.FromMinutes(5)))
```

The timeout is measured from the latest new chunk. Set it longer than the longest pause between two chunks.

With MQTT, it runs only while the client is waiting for the next message: neither the time spent processing the other messages nor a chunk already received and waiting to be read makes it elapse. An incomplete message is therefore discarded later if the client is busy, and holds back its chunks until then. With [parallel processing](xref:mqtt-subscription#parallel-processing-and-backpressure), each parallel execution measures the timeout on its own, whatever the others are doing. The timeout starts again when the messages are replayed, for example by the [retry policy](xref:error-policies) or after a reconnection.

With Kafka, the timeout of a <xref:Silverback.Messaging.Messages.BinaryMessage> keeps running until the subscriber has read the `Content` to the end, even if all the chunks were received. Set it also longer than the time the subscriber needs to process a chunk, including the last one. If the subscriber is reading the `Content` when the timeout elapses, the read throws an `OperationCanceledException`. With batch processing, let it propagate: the error policy is then applied to the whole batch.

It applies to the chunked messages only: the batches are completed according to their max wait time (see <xref:batch-processing>), while a custom sequence sets its own timeout in its constructor (30 minutes by default).

## Chunked Messages in Batches

With Kafka, the chunked messages can be consumed with batch processing (see <xref:batch-processing>): the chunks are reassembled and the message is added to the batch. A <xref:Silverback.Messaging.Messages.BinaryMessage> is added to the batch with its first chunk, and its `Content` stream receives the next chunks while the subscriber reads it. If the subscriber moves on without reading the `Content` to the end, the binary message counts as processed once the batch completes: the batch is committed and the remaining chunks are skipped as an incomplete message, logging a warning.

> [!Warning]
> Without a max wait time, a batch whose subscriber doesn't read a chunked binary message to the end stalls, unless the message is the last of the batch: the next chunk waits to be read, so the next messages of the partition can't be added to the batch. The stall lasts until the [chunk timeout](#timeout) of the binary message elapses, which discards its remaining chunks as an incomplete message and lets the batch move on (the binary message is then committed with the batch), or until the consumer is stopped or the partition is revoked, which rolls the batch back, so that it's consumed again afterwards. Set a max wait time or always read the `Content` to the end.

> [!Note]
> A chunk discarded without being processed (e.g., the remaining chunks of a binary message that the subscriber didn't read to the end, a duplicated chunk or a chunk of an incomplete message) isn't committed while a batch (or another chunked message) of the same partition is pending or still being processed or committed, or while the consumer is stopping or the partition is being revoked or rolled back, since the Kafka commit is cumulative and would implicitly commit the messages of the batch before they're processed. It's committed by the next commit instead, or consumed and discarded again if the partition is read again. This is usually the case for the remaining chunks of the binary message, which are discarded while the completed batch is being committed, and the chunk being read when the batch completed might be left out of the batch commit as well.
>
> No message is lost and nothing is committed out of order, but until the next message of the partition is committed:
>
> - the consumer lag stays at those few offsets, if the partition is idle;
> - <xref:Silverback.Testing.ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(System.String[])> and <xref:Silverback.Testing.IKafkaTestingHelper.WaitUntilAllMessagesAreCommittedAsync(System.String[])> (see <xref:testing>) don't complete and time out, since those offsets are neither stored nor committed;
> - those chunks are consumed and discarded again after a restart or a rebalance.
>
> MQTT isn't affected: the clients with batch processing reject the chunks (see above), and the discarded chunks are acknowledged right away.

## Interleaved or Missing Chunks

### MQTT

The messages whose chunks are interleaved are all delivered, each one once its last chunk is received. An incomplete message never reaches the subscribers and the [error policies](xref:error-policies) aren't applied to it, not even `MoveTo`. It's discarded and acknowledged, logging a warning, when:

- a chunk is missing: a later one is received instead;
- its first chunk is received again: the message starts again from it;
- a message made of a single chunk is received with the same `x-chunk-message-id` (or message key, if its header is renamed);
- the [chunk timeout](#timeout) elapses.

A chunk that doesn't belong to any message being received is acknowledged and logged on its own, without affecting the other messages: a chunk received before the first one of its message (e.g., because the consumer subscribed in the meantime, or because its message was discarded or already processed), a retained chunk other than the first one, a chunk with a negative index, or a chunk with neither the `x-chunk-message-id` header nor the message key header. The same goes for a chunk older than the last one received. If the last one is received again, the duplicate is ignored and acknowledged with its message.

### Kafka

Silverback doesn't verify that the chunks of a message are contiguous. When they aren't (e.g., two producers writing chunked messages to the same Kafka partition), the outcome depends on the configuration:

- Without batch processing, any other message consumed before the last chunk discards the incomplete message, which is committed and lost.
- With batch processing, the other messages are added to the batch and the incomplete message is discarded only by the first chunk of the next chunked message or when its [chunk timeout](#timeout) elapses. Meanwhile, the chunks discarded without being processed aren't committed (see [Chunked Messages in Batches](#chunked-messages-in-batches)).
- A missing chunk fails the reading of the `Content` of a <xref:Silverback.Messaging.Messages.BinaryMessage> with a <xref:Silverback.Messaging.Sequences.SequenceException>. Let it propagate, so that the error policies are applied: if the binary message started a batch without max wait time and the subscriber swallows the exception, the consumer stalls and can't be stopped.
- With `ProcessAllPartitionsTogether`, the chunks are interleaved with the messages of the other partitions, so the chunked messages are discarded and lost as described above. Chunking isn't supported with this setting.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:producing-chunking> guide
- <xref:default-headers> guide
