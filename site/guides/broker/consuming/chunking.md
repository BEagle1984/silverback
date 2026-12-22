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
> If the subscriber of a <xref:Silverback.Messaging.Messages.BinaryMessage> returns without reading its `Content` to the end while the consumer is stopping, the message isn't committed and is consumed again.

> [!Important]
> The chunks belonging to the same message are expected to be contiguous and in strict order. When using Kafka, the chunks belonging to the same message must also be in the same partition, with no other message in between, and the partitions must be processed independently (the default): chunking isn't supported with `ProcessAllPartitionsTogether`, since the chunks would be interleaved with the messages of the other partitions (see [Interleaved or Missing Chunks](#interleaved-or-missing-chunks)).

> [!Important]
> **MQTT Notes**
>
> - Chunking requires MQTT 5.
> - The chunks must be contiguous in all the messages consumed by the client, not only in their topic: any other message received between the chunks, from any topic of the client, discards the incomplete message, which is acknowledged and lost. Consume the chunked messages with a dedicated client, subscribed only to their topic, and not through a shared subscription, which spreads them across the consumers.
> - Chunking can't be combined with batch processing (see <xref:batch-processing>). A client with batch processing rejects each chunk with a <xref:Silverback.Messaging.Sequences.SequenceException>, which the error policy of the endpoint handles separately for each chunk (e.g. skipping the chunks, with a [callback](xref:error-policies#callbacks) to keep track of them). The messages fitting in a single chunk aren't affected.
> - With QoS 1 or 2, the broker stops delivering when too many messages are waiting for acknowledgment. The number of chunks of a message must therefore not exceed the `ReceiveMaximum` of the client (see `LimitUnacknowledgedPublications` in [Other Connection Settings](xref:mqtt#other-connection-settings)) and the limit enforced by the broker. Otherwise, the consumer stalls until the [chunk timeout](#timeout) elapses and then discards the message.

## Timeout

An incomplete message is discarded, logging a warning, when its next chunk isn't received within 30 minutes. Use `WithChunkTimeout` to change the timeout of an endpoint:

```csharp
.Consume<MyMessage>(endpoint => endpoint
    .ConsumeFrom("my-topic")
    .WithChunkTimeout(TimeSpan.FromMinutes(5)))
```

The timeout is measured from the latest new chunk. For a <xref:Silverback.Messaging.Messages.BinaryMessage> it keeps running until the subscriber has read the `Content` to the end, even if all the chunks were received. Set it longer than the longest pause between two chunks, and than the time the subscriber needs to process a chunk, including the last one.

If the subscriber is reading the `Content` when the timeout elapses, the read throws an `OperationCanceledException`. With batch processing, let it propagate: the error policy is then applied to the whole batch.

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

Silverback doesn't verify that the chunks of a message are contiguous. When they aren't (e.g., two producers writing chunked messages to the same Kafka partition), the outcome depends on the configuration:

- Without batch processing, any other message consumed before the last chunk discards the incomplete message, which is committed (or acknowledged) and lost.
- With batch processing (Kafka only), the other messages are added to the batch and the incomplete message is discarded only by the first chunk of the next chunked message or when its [chunk timeout](#timeout) elapses. Meanwhile, the chunks discarded without being processed aren't committed (see [Chunked Messages in Batches](#chunked-messages-in-batches)).
- A missing chunk fails the reading of the `Content` of a <xref:Silverback.Messaging.Messages.BinaryMessage> with a <xref:Silverback.Messaging.Sequences.SequenceException>. Let it propagate, so that the error policies are applied: if the binary message started a batch without max wait time and the subscriber swallows the exception, the consumer stalls and can't be stopped.
- With `ProcessAllPartitionsTogether`, the chunks are interleaved with the messages of the other partitions, so the chunked messages are discarded and lost as described above. Chunking isn't supported with this setting.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:producing-chunking> guide
- <xref:default-headers> guide
