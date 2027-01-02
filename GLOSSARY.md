# Silverback

A .NET message bus that bridges an in-process publisher/subscriber with Kafka and MQTT.

## Language

### Messages

**Message key**:
The value that Kafka stores next to a message and uses to choose its partition and to compact a topic. MQTT messages have none.
_Avoid_: Kafka key header, partition key, message id

**Broker metadata**:
The data of a message that only one broker defines and that is neither its payload nor one of its headers, such as the message key in
Kafka or the response topic in MQTT.
_Avoid_: Internal headers, extensions, broker properties

### Publishing

**Result**:
A value that a subscriber returns to the publisher of the message.
_Avoid_: Response, reply

**Returned message**:
A message that a subscriber returns to have it published in turn. It's never a result.
_Avoid_: Forwarded message

**Republish**:
To publish a returned message through the publisher that published the original one.

**Forwarded result**:
A result of a returned message's subscriber, which becomes a result of the subscriber that returned the message.

### Broker callbacks

**Broker callback**:
A handler invoked when a broker client, or the set of all broker clients, raises a lifecycle event such as a partitions assignment, a
connection or new statistics.
_Avoid_: Hook, event handler

**Global callback**:
A broker callback for an event that concerns all broker clients together, such as their configuration or connection.

**Broker-wide callback**:
A broker callback bound to every client of one broker, Kafka or MQTT.

**Client callback**:
A broker callback bound to a single client: one Kafka consumer, one Kafka producer or one MQTT client.
_Avoid_: Bound callback, per-consumer callback

### Client lifecycle

**Lifecycle request**:
A call to connect, disconnect, reconnect or dispose a broker client.

**Superseded**:
Said of a lifecycle request that a later one replaced before it was completed.
_Avoid_: Overtaken, canceled

**Reconnection**:
A disconnection followed by a connection, requested as one.

**Lost connection**:
A connection that ended without a lifecycle request. The MQTT client establishes it again by itself, which isn't a reconnection.

### Consuming

**Topic pattern**:
A subscription that covers every topic matching it: a regular expression in Kafka or a filter with
wildcards in MQTT. The user documentation calls the MQTT one a wildcard topic filter.
_Avoid_: Regex subscription, wildcard subscription

**Broker message**:
One message as the broker transmits it: a Kafka record or an MQTT publish. Each chunk is its own broker message.

**Channel**:
A lane of a consumer whose messages are processed in order: one Kafka partition, all the partitions of a consumer together, or one of
the parallel lanes of an MQTT consumer.
_Avoid_: Partition channel

**Channel incarnation**:
One life of a channel. It decides and carries out the outcome of each of its consumer transactions; the incarnations of a channel never
overlap. It is live while it reads, ending once a rollback, stop, seek, revocation, loss of the partition, lost connection or disposal
stops its reading, and dead once all its consumer transactions are completed and all its work has finished.
_Avoid_: Outcome owner, generation

**Lost partition**:
A Kafka partition taken away from the consumer without a revocation, e.g. after a session timeout. Another consumer may already own it, so
the processing in progress isn't waited for and its offsets aren't committed or stored anymore.
_Avoid_: Revoked partition

**Delivery**:
One broker message received by a channel incarnation. Each chunk is its own delivery, and a message replayed or redelivered is a new
delivery.
_Avoid_: Entry, record, receipt

**Consumed message**:
One logical message: a plain message and its delivery, or a chunked message and the deliveries of the chunks it is assembled from. A
chunk that belongs to no such message is a consumed message of its own.
_Avoid_: Unit, logical message, inbound message

**Buffered chunked message**:
A chunked message whose chunks are collected in memory and processed once the message is complete.

**Incremental chunked message**:
A chunked message whose content is streamed to the subscriber while its later chunks are still being consumed.
_Avoid_: Streamed chunked message

**Custom sequence**:
Messages of an endpoint that are processed as one consumer transaction and whose limits are defined by the messages themselves, as
described by a sequence reader, instead of by a size or a time. Unrelated messages can arrive in between.
_Avoid_: Set, message group

**Consumer transaction**:
The consumed messages that the subscribers process as one and that get exactly one outcome: a single message, a batch, a custom
sequence, or one message of a streaming session.
_Avoid_: Root, root transaction, consumed root

**Streaming session**:
One run of the stream subscribers of a channel within a channel incarnation. It isn't a consumer transaction and has no outcome.

**Streamed transaction**:
The consumer transaction of one message pushed into a streaming session.
_Avoid_: Streamed root

**Fact**:
Something that happened to a consumer transaction: it was processed, it failed, it was canceled, it timed out, or its subscribers
stopped pulling. Facts arrive in any order, and the outcome is decided from them.

**Outcome**:
What the consumer does with a consumer transaction, decided once from its facts and final once the transaction is completed. Every
delivery gets the outcome of its transaction.

**Committed**:
The outcome of a consumer transaction whose subscribers finished without failing: it's committed to the broker. It includes the messages
that they deliberately left unread, unless they left because the transaction was canceled.

**Skipped**:
The outcome of a consumer transaction that isn't processed but is committed to the broker like a processed one.

**Rolled back**:
The outcome of a consumer transaction that is consumed again, unless a seek moves past it: its channel incarnation ends and a failed
attempt is counted.

**Stopped**:
The outcome of a consumer transaction whose failure stops the consumer: it isn't committed, and a failed attempt is counted.

**Released**:
The outcome of a consumer transaction that is left for redelivery, unless a seek moves past it, without a commit or a counted failed
attempt. No error policy decided it: none ran, or the one running was canceled or failed because the connection was lost. A message that
a policy skips or moves while its consumer is stopping is released as well, since the stop itself can have caused the failure. An MQTT
batch or custom sequence is skipped nevertheless.

**Primary failure**:
The one exception the error policies receive for a failed consumer transaction.

**Completed**:
A consumer transaction whose outcome took effect. Its outcome is final.
_Avoid_: Settled, finalized

**Resolved**:
A delivery whose consumer transaction completed as Committed or Skipped. On MQTT it stays resolved when its channel incarnation ends, as
long as the connection lasts.

**Ledger**:
The deliveries of a channel incarnation that aren't resolved yet, in receive order.

**Commit callback**:
A callback awaited while a Committed or Skipped consumer transaction is committed, before the broker commit. Its failure can change the
outcome. It isn't a broker callback: no event of a broker client raises it.
_Avoid_: Settlement hook, transaction events

### Kafka consuming

**End of partition**:
The position after the last record currently in a partition.
_Avoid_: EOP

**Catch-up**:
Consuming the assigned partitions until each of them reaches its end of partition, to then notify that the consumer is caught up.
_Avoid_: Drain, initial load, bootstrap

**Caught up**:
A partition is caught up when its end of partition is reached and every delivery before it is resolved, except those of a message or
sequence still waiting for input; a consumer is caught up when all its assigned partitions are.
_Avoid_: Drained, at EOF

**Resolved prefix**:
The deliveries of a Kafka partition before its first unresolved delivery: what can be committed and stored.
_Avoid_: Settled prefix, contiguous settled prefix

### MQTT consuming

**In-flight window**:
The number of QoS 1 and 2 messages an MQTT broker delivers to a client before it waits for acknowledgments.
_Avoid_: Unacknowledged limit

**Held acknowledgment**:
The MQTT acknowledgment of a resolved delivery that waits for the earlier messages of the client.
_Avoid_: Pending acknowledgment, deferred acknowledgment
