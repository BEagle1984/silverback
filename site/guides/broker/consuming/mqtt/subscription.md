---
uid: mqtt-subscription
description: "Subscribe MQTT consumers with topic filters and wildcards or shared subscriptions, and see how parallel processing, backpressure and redelivery work."
---

# MQTT Subscription and Processing

This guide covers how the MQTT consumer endpoints subscribe their topics and how the received messages are processed. See <xref:mqtt> for the client configuration, such as the persistent sessions, and the options shared by the producer and consumer endpoints, such as the quality of service.

## Topic Filters and Wildcards

`ConsumeFrom` accepts one or more topics or topic filters, including the MQTT wildcards:

- `+` matches exactly one topic level (e.g. `sensors/+/readings` matches `sensors/1/readings`, but not `sensors/1/2/readings`).
- `#` matches any number of levels, including the parent level, and must be the last level (e.g. `sensors/#` matches `sensors`, `sensors/1` and `sensors/1/readings`).

Each wildcard must occupy an entire level: Silverback rejects an invalid filter such as `sensors/#/readings` or `sensors+` when validating the configuration. As defined by the MQTT specification, the filters starting with a wildcard (e.g. `#` or `+/readings`) don't match the topics starting with `$`, such as `$SYS/...`.

```csharp
.Consume<SensorReading>("readings", endpoint => endpoint
    .ConsumeFrom("sensors/+/readings", "legacy/sensors/#")
    .WithAtLeastOnceQoS())
```

Each received message is matched to the endpoint whose topic filters match its topic. The actual topic of a message consumed through a wildcard topic filter is available via the envelope endpoint:

```csharp
public Task HandleAsync(IInboundEnvelope<SensorReading> envelope)
{
    string topic = envelope.Endpoint.RawName;
    // ...
}
```

> [!Note]
> The same topic can't be subscribed by multiple endpoints in the same client, nor more than once through shared subscriptions (e.g. `orders` and `$share/group/orders`, or `$share/group1/orders` and `$share/group2/orders`), since the broker delivers a copy of each message per subscription. Use separate clients if you need to subscribe the same topic with a different configuration.

## Shared Subscriptions

MQTT 5 shared subscriptions allow multiple clients to share the load of a subscription: each message is delivered to only one of the clients in the group. Use the `$share/{group}/{filter}` syntax:

```csharp
.AddClient("my-client", client => client
    .WithClientId($"my-service-{instanceId}")
    .Consume<MyMessage>("endpoint1", endpoint => endpoint
        .ConsumeFrom("$share/my-service/messages/my")
        .WithAtLeastOnceQoS()))
```

Silverback strips the `$share/{group}/` prefix when matching the received messages to the endpoint.

Before disconnecting, a client with shared subscriptions, whose session ends with the connection, unsubscribes its topic filters and waits for the broker to confirm, so that it leaves the share groups while still connected. Otherwise, a broker could route a message to the disconnecting client and drop it when the session ends. A client with a [persistent session](xref:mqtt#persistent-sessions) keeps its subscriptions, for the broker to queue the messages until it reconnects. If the unsubscription fails or doesn't complete within the configured timeout, or the broker rejects it, Silverback logs a warning (`UnsubscribeError` or `UnsubscriptionRejected`) and disconnects anyway.

## Rejected Subscriptions

If the broker rejects a subscription (e.g. because the client isn't authorized to subscribe the topic), Silverback logs an error (`SubscriptionRejected`) and the other topic filters of the client remain subscribed. If all the topic filters are rejected, the consumer isn't reported as connected. The rejected topic filters are subscribed again only when the client reconnects.

## Parallel Processing and Backpressure

By default, the messages consumed by a client are processed sequentially, one at a time. Use `EnableParallelProcessing` to process multiple messages concurrently.

```csharp
.AddClient("my-client", client => client
    .WithClientId("client1")
    .EnableParallelProcessing(10)
    .LimitBackpressure(5)
    .Consume<MyMessage>("endpoint1", endpoint => endpoint
        .ConsumeFrom("messages/topic1", "messages/topic2")
        .WithAtLeastOnceQoS()))
```

Use `LimitBackpressure(n)` to limit how many incoming messages Silverback buffers per parallel execution. The total buffer capacity per client is `n × MaxDegreeOfParallelism`, excluding the messages already being processed. The default backpressure limit is 2. This setting controls Silverback's processing buffers, not the buffers in MQTTnet or in the broker.

> [!Warning]
> With parallel processing enabled, the messages are distributed across the parallel executions and the processing order is no longer guaranteed, not even for messages coming from the same topic.

Both settings apply to the whole client, not to a single endpoint. Use `DisableParallelProcessing()` to restore the sequential processing.

## Acknowledgments

A message is acknowledged only once it has been successfully processed, skipped or moved, and with QoS 1 and 2 only after all the QoS 1 and 2 messages that the client received before it, from any topic. The MQTT specification requires this order, and some brokers stop delivering to a client that doesn't respect it.

The order doesn't delay the processing: only the acknowledgment waits. With parallel processing, batches or [chunked messages](xref:consuming-chunking), this means that:

- A message that takes long, a batch still being filled or an incomplete chunked message holds back the acknowledgments of all the messages received after it, also the ones of the other endpoints and parallel executions, and the filtered or skipped ones. Use separate clients for the endpoints that must not affect each other.
- The broker stops delivering when too many messages are waiting for acknowledgment, until the first one is processed. The limit is the lower one between the *Receive Maximum* of the client (see `LimitUnacknowledgedPublications` in [Other Connection Settings](xref:mqtt#other-connection-settings)) and the one enforced by the broker, which is often much lower (e.g. 20 by default for `max_inflight_messages` in Mosquitto, and 32 for `max_inflight` in EMQX). EMQX with durable sessions can stop much earlier: it delivers the next messages only once the ones delivered so far are acknowledged, so a [batch](xref:batch-processing) can have to wait for its max wait time even if more messages are available.
- The messages waiting for acknowledgment are kept in memory with their payload, also if they are processed already, in addition to the buffered ones. Lower `LimitUnacknowledgedPublications` if they are large.
- With a persistent session, if the client disconnects or the connection is lost, the messages already processed whose acknowledgment is held back are delivered and processed again. This also applies to a graceful shutdown, if a message received before them isn't processed to the end.

If an acknowledgment can't be sent, or isn't sent within the timeout set with `WithAcknowledgmentTimeout`, the client reconnects. The error policies aren't applied, since the message was processed already. The client closes the connection and waits for the subscribers before connecting again: producing with it can fail in the meantime.

If the broker sends again a message that it's still waiting to be acknowledged on the same connection, the message is ignored.

## Redelivery and Error Handling

The broker redelivers the unacknowledged messages after a reconnection only with QoS 1 or 2 and a [persistent session](xref:mqtt#persistent-sessions), so the subscribers must tolerate processing the same message more than once.

The error policies work with MQTT as with Kafka, with some differences: MQTT can't re-read a message from the broker, so the retry policy reprocesses the message held locally. While a message is being retried, the processing channel it belongs to is blocked, and its open batches and streams, including the ones of the other endpoints, are interrupted. With the default sequential processing, the whole client stops processing messages. With parallel processing, the other channels keep processing only until the buffer of the blocked channel is full, since the messages are distributed round-robin, or until the *Receive Maximum* is reached. See <xref:error-policies> for the details.

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:consuming>
- <xref:mqtt>
- <xref:error-policies>
