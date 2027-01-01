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
> All chunks belonging to the same message are acknowledged/committed at once, when the full message has been reassembled and processed by the subscriber. Similarly, when an exception is thrown, the error policy is applied to all chunks. If the consumer stops before the last chunk is received, the message is consumed again from its first chunk.

> [!Important]
> The chunks belonging to the same message are expected in strict order. When using Kafka, they must also be in the same partition, with the same message key and no other message of that partition in between (see [Interleaved or Missing Chunks](#interleaved-or-missing-chunks)).

> [!Important]
> **MQTT Notes**
>
> - Chunking requires MQTT 5.
> - Other messages can be received between the chunks, also the chunks of other messages of the same topic. The chunks are matched by topic and `x-chunk-message-id` header, which Silverback sets automatically. If the message key header is [renamed](xref:default-headers#customizing-default-header-names), the chunks carry that header instead and are matched by it. A client that doesn't use Silverback must set `x-chunk-message-id` to the same value on all the chunks of a message, and to a different one for each message.
> - The [MoveTo](xref:error-policies) policy uses the key of the moved message (e.g. its Kafka key) as `x-chunk-message-id`. Don't move messages with the same key to the same topic at the same time, for example from multiple partitions: their chunks are mixed up and the messages are lost or delivered with the wrong content.
> - Don't consume the chunked messages through a shared subscription, which spreads the chunks across the consumers.
> - Chunking can't be combined with batch processing (see <xref:batch-processing>). A client with batch processing rejects each chunk with a <xref:Silverback.Messaging.Sequences.SequenceException>, which the error policy of the endpoint handles separately for each chunk (e.g. skipping the chunks, with a [callback](xref:error-policies#callbacks) to keep track of them). The messages fitting in a single chunk aren't affected.
> - With QoS 1 or 2, the broker stops delivering when too many messages are waiting for acknowledgment, and the chunks are acknowledged only once their message is processed or discarded. An incomplete message also holds back the acknowledgment of all the messages received after its first chunk (see [Acknowledgments](xref:mqtt-subscription#acknowledgments)). All the messages and chunks that the client receives until then, including the duplicated ones, must therefore not exceed its `ReceiveMaximum` (see `LimitUnacknowledgedPublications` in [Other Connection Settings](xref:mqtt#other-connection-settings)) and the limit enforced by the broker. Otherwise, the client stalls until the [chunk timeout](#timeout) elapses and the incomplete messages are discarded: use a shorter timeout if the publishers can be interrupted.
> - With QoS 0 nothing limits the incomplete messages, not even `LimitBackpressure`: each one is kept in memory until the [chunk timeout](#timeout) elapses. Use a shorter timeout if the publishers can be interrupted or the chunks can be lost.
> - The chunks of the incomplete messages aren't acknowledged when the consumer stops or the connection is lost. When the consumer is started again on the same connection, the messages are collected again from their first chunk. After a lost connection, the broker delivers the chunks again only with a persistent session and QoS 1 or 2, like any other unacknowledged message.
> - <xref:Silverback.Testing.ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(System.String[])> (see <xref:testing>) doesn't complete and times out while a message is incomplete, since its chunks aren't acknowledged.
> - The [custom behaviors](xref:consumer-behaviors#custom-behaviors) sorted before the raw sequencer are executed for each chunk and must follow some rules.

## Buffered or Incremental Processing

A chunked message is either collected in memory and processed once its last chunk is received (buffered), or processed while its chunks are still being received (incremental). The configuration of the consumer decides which one:

| Consumer | Processing |
| :--- | :--- |
| Kafka, with the partitions processed independently (the default) | Incremental |
| Kafka, on an endpoint with [batch processing](xref:batch-processing) or [`AllowStreaming`](xref:batch-processing#streaming) | Buffered |
| Kafka, with `ProcessAllPartitionsTogether` | Buffered |
| Kafka, when a custom <xref:Silverback.Messaging.Sequences.ISequenceReader> that handles the deserialized messages is registered, whatever the endpoint | Buffered |
| MQTT | Buffered |

A buffered message is processed exactly like a message that isn't chunked, also when consuming a <xref:Silverback.Messaging.Messages.BinaryMessage>, whose `Content` is complete when it reaches the subscriber. If a subscriber handling the single message returns without failing, the message is committed, even if the `Content` wasn't read to the end because the consumer is stopping or its Kafka partition was [sought](xref:kafka-subscription#pause-resume-and-seek).

When the processing is incremental, the `Content` of a <xref:Silverback.Messaging.Messages.BinaryMessage> is streamed to the subscriber while its chunks are received, without ever loading the whole message in memory: use it for the large files, on a consumer without any of the settings above. The other messages, such as the JSON ones, still reach the subscriber once they are complete. If the subscriber returns without reading the `Content` to the end while the consumer is stopping, or while its Kafka partition is being revoked, the message isn't committed and is consumed again (by the next owner of the partition, if revoked). The same applies if the Kafka partition is [sought](xref:kafka-subscription#pause-resume-and-seek) while the chunks are being received, but the message is consumed again only if it follows the new offset.

### Memory

Plan the memory for the whole content of the buffered messages. There is no size limit to protect the application, except that a message can't exceed 2 GB: the chunk that exceeds it fails and is handled by the [error policies](xref:error-policies).

- While it's being received, a message can take up to three times its size for a moment, since the buffer that collects its chunks is replaced by a larger one as it grows. Once complete, it can take up to twice its size, because the buffer isn't cut to the size of the message.
- At most one incomplete message is kept per Kafka partition. With MQTT there can be many (see the notes above).
- All the messages of a batch are kept in memory until the batch is processed, and each partition builds its own batch.

For example, a batch of 100 files of 200 MB takes from 20 GB up to 40 GB for each partition assigned to the consumer, depending on how much larger than the files their buffers are. Use a smaller batch size, or consume the large files from their own topic, with a consumer that streams them.

## Timeout

An incomplete message is discarded, logging a warning, when its next chunk isn't received within 30 minutes. Use `WithChunkTimeout` to change the timeout of an endpoint:

```csharp
.Consume<MyMessage>(endpoint => endpoint
    .ConsumeFrom("my-topic")
    .WithChunkTimeout(TimeSpan.FromMinutes(5)))
```

The timeout is measured from the latest new chunk. Set it longer than the longest pause between two chunks.

With MQTT, it runs only while the client is waiting for the next message: neither the time spent processing the other messages nor a chunk already received and waiting to be read makes it elapse. An incomplete message is therefore discarded later if the client is busy, and holds back its chunks until then. With [parallel processing](xref:mqtt-subscription#parallel-processing-and-backpressure), each parallel execution measures the timeout on its own, whatever the others are doing. The timeout starts again when the messages are replayed, for example by the [retry policy](xref:error-policies) or after a reconnection.

With Kafka, the timeout of a [buffered](#buffered-or-incremental-processing) message also runs only while the consumer is waiting for the next message of the partition (or of any partition, with `ProcessAllPartitionsTogether`), and it doesn't elapse while the partition is paused at its end by [`DisconnectWhenCaughtUp`](xref:kafka-catch-up). Until the timeout elapses, the offsets of the partition aren't committed past the incomplete message, whose chunks stay in memory. With `ProcessAllPartitionsTogether` this lasts as long as the other partitions keep the consumer busy, unless another message of the same partition is received.

With Kafka, the timeout of any chunked message, buffered or incremental, can also elapse while its next chunk is still to be polled, for example because the consumer is held back by the messages of another partition. Set it longer than the time needed to process them, otherwise a complete message can be discarded as incomplete.

The timeout of an incremental <xref:Silverback.Messaging.Messages.BinaryMessage> keeps instead running until the subscriber has read the `Content` to the end, even if all the chunks were received. Set it also longer than the time the subscriber needs to process a chunk, including the last one. If the subscriber is reading the `Content` when the timeout elapses, the read throws an `OperationCanceledException`.

It applies to the chunked messages only: the batches are completed according to their max wait time (see <xref:batch-processing>), while a custom sequence sets its own timeout in its constructor (30 minutes by default).

## Chunked Messages in Batches

With Kafka, the chunked messages can be consumed with batch processing (see <xref:batch-processing>): each one is added to the batch once complete, and counts as a single message. The subscriber can move on to the next message without reading the `Content` of a <xref:Silverback.Messaging.Messages.BinaryMessage> to the end. See [Memory](#memory) for the memory needed.

An incomplete message never joins the batch and doesn't make it fail. If a chunked message fails before being added to the batch, for example because it can't be decrypted or deserialized, and is skipped or moved by the error policies, the messages already in the batch aren't affected either. If it's retried or stops the consumer, the batch is consumed again with it.

> [!Note]
> The Kafka commit is cumulative. The chunks discarded while a batch (or another chunked message) of the same partition is pending aren't committed on their own, not to commit the messages of the batch before they're processed. They're committed together with it instead, or consumed and discarded again if the partition is read again. Until then, <xref:Silverback.Testing.ITestingHelper.WaitUntilAllMessagesAreConsumedAsync(System.String[])> and <xref:Silverback.Testing.IKafkaTestingHelper.WaitUntilAllMessagesAreCommittedAsync(System.String[])> (see <xref:testing>) don't complete.

## Interleaved or Missing Chunks

### MQTT

The messages whose chunks are interleaved are all delivered, each one once its last chunk is received. An incomplete message never reaches the subscribers and the [error policies](xref:error-policies) aren't applied to it, not even `MoveTo`. It's discarded and acknowledged, logging a warning, when:

- a chunk is missing: a later one is received instead;
- its first chunk is received again: the message starts again from it;
- a message made of a single chunk is received with the same `x-chunk-message-id` (or message key, if its header is renamed);
- the [chunk timeout](#timeout) elapses.

A chunk that doesn't belong to any message being received is acknowledged and logged on its own, without affecting the other messages: a chunk received before the first one of its message (e.g., because the consumer subscribed in the meantime, or because its message was discarded or already processed), a retained chunk other than the first one, a chunk with a negative index, or a chunk with neither the `x-chunk-message-id` header nor the message key header. The same goes for a chunk older than the last one received. If the last one is received again, the duplicate is ignored and acknowledged with its message.

### Kafka

The chunks are matched by partition and message key, as received. Any other message of the same partition received before the last chunk discards the incomplete message, for example when two producers write chunked messages to the same partition. The messages of the other partitions don't affect it, not even with `ProcessAllPartitionsTogether`.

The [error policies](xref:error-policies) aren't applied to an incomplete message. It's discarded and committed, logging a warning, when:

- another message of the partition is received, with a different key, not chunked or made of a single chunk;
- a chunk is missing: a later one is received instead;
- its first chunk is received again: the message starts again from it;
- a chunk or another message of the partition fails before it's recognized (e.g., in a [custom behavior](xref:consumer-behaviors#custom-behaviors)) and is skipped or moved by the error policies;
- the [chunk timeout](#timeout) elapses.

If the chunks were already being read by the subscriber of a <xref:Silverback.Messaging.Messages.BinaryMessage> (see [Buffered or Incremental Processing](#buffered-or-incremental-processing)), the read throws an `OperationCanceledException`.

A chunk that doesn't belong to the message being received, because it's received before the first one or has a negative index, is skipped and logged on its own. The same goes for a chunk older than the last one received, or received again after its message was completed, except for the first chunk, which starts a new message. If the last one received is repeated while the message is still incomplete, the duplicate is ignored.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:producing-chunking> guide
- <xref:default-headers> guide
