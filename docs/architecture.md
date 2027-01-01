# Architecture

An overview of the packages, for the contributors and the agents working on the code. The packages are layered, and each layer
extends the one below it through DI registrations and pipeline behaviors.

## Silverback.Core: in-process bus

`IPublisher` runs each message through the sorted `IBehavior` pipeline (`BehaviorsProvider`), then invokes the matching subscribed
methods. `SubscribedMethodsCache` finds these in the registered subscriber types. Argument resolvers allow a subscriber to take a single
message, a collection or a stream (`IMessageStreamEnumerable`/`IAsyncEnumerable`). `ReturnedMessagesRepublisher` tells the messages
returned by a subscriber from its results and republishes them, and `SubscriberResultsCollector` decides which results match the type
expected by the publisher. Core also contains distributed locks, distributed background services and the `ExtensibleFactories` used for
pluggable serializers, storage and similar components.

## Silverback.Integration: broker-agnostic bridge

`Silverback.Integration` stays broker-agnostic so that more brokers can be added, but never at the cost of a broker's native strengths
(for Kafka: throughput, partitioning, buffering). The abstractions define the contract and each broker meets it in its own way, not
through a lowest common denominator. Kafka and MQTT, which differ a lot, are the check that the abstractions are general
([ADR 0001](adr/0001-broker-agnostic-integration.md)).

- **Producing.** `OutboundRouterBehavior` is a bus behavior with sort index -100. It wraps each published message that matches a producer
  endpoint in an `IOutboundEnvelope` and hands it to the `IProducer`. `Producer` then runs the `IProducerBehavior` pipeline (activity,
  headers, enrichers, key, filter, validation, serialization, encryption, chunking, header mapping) and calls the broker-specific
  `ProduceCore`/`ProduceCoreAsync`. The endpoint's `IProduceStrategy` decides whether the message goes to the broker directly or to the
  transactional outbox (`OutboxProduceStrategy`). Outbox messages are produced later by `OutboxWorker`.
- **Consuming.** `Consumer<TIdentifier>` is the base class of the broker consumers. A broker-specific `ConsumerChannelsManager<TChannel>`
  feeds each message into a `ConsumerPipelineContext`, which passes through the `IConsumerBehavior` pipeline. In order, that is activity,
  fatal-exception logging, header mapping, the transaction handler (commit, rollback and error policies), raw sequencing, decryption,
  binary messages, deserialization, validation, headers, then sequencing into batches, chunks and streams. Last comes
  `PublisherConsumerBehavior` (sort index 2000), which publishes the inbound envelope to the bus and therefore to the subscribers.
- Pipeline order is defined only by the constants in `BrokerBehaviorsSortIndexes` (`Producer`/`Consumer`). A custom behavior positions
  itself relative to these constants.
- **Error policies** (`Consuming/ErrorHandling`): retry, skip, move and stop, which can be chained.
- **Sequences** (`Messaging/Sequences`): batch, chunking and unbounded streams. They span several consumed messages and are tracked
  in a `SequenceStore`. Many chunked messages aren't sequences: their chunks are collected in memory (`BufferedChunkedMessages`) and
  the rest of the pipeline runs once, for the whole message. This applies to MQTT, and to Kafka with batches, streaming, custom
  sequences or partitions processed together. Only the other ones from Kafka are a `ChunkSequence`, processed while it's received.
- `BrokerClientsConnectorService` connects and disconnects all broker clients along with the host lifecycle.
- Storage abstractions cover the outbox, client-side offsets and locks.

## Broker packages

- **Silverback.Integration.Kafka** hides Confluent.Kafka behind `IConfluentConsumerBuilder`, `IConfluentProducerBuilder` and
  `IConfluentAdminClientFactory` (in `Messaging/Broker/Kafka`). Confluent's `Consume` is synchronous, so `KafkaConsumer` runs one
  long-running consume loop (`ConsumeLoopHandler`). The loop writes into per-partition `PartitionChannel`s, which are processed
  concurrently up to `MaxDegreeOfParallelism`. A stop, a rollback, a seek, a revocation or a loss ends a channel, which stays registered
  until all its processing has completed. Only then can the next channel seek and read the same partition, so the two never overlap.
  Each channel incarnation records the outcome of its messages in a `DeliveryLedger`, which reports the resolved ones to the
  `ResolvedPrefixTracker` of the partition. The resolved prefix is the only source of the offsets that are committed, stored client-side or
  sent to a transaction, and of the position that a partition restarts from, unless it was sought (`PartitionPosition` holds both). A
  tracker is replaced and never reset when the partition is assigned, sought or restarted, so a late outcome can't move the new position.
  Everything that the consumer remembers about a partition is in its `PartitionState`, created by `PartitionStates` when the partition is
  first seen and dropped only when the client connects again: the ownership, the `PartitionPosition`, the reasons for being paused, the end
  held until a channel can read it, and the `PartitionCatchUp`. The state decides what each event means, and returns what's left to be done
  with the client and the channels to the `KafkaConsumer`, which calls it while holding the assignment lock.
  The offsets are sent to the broker by the `OffsetsCommitter` of the consumer, in the background except for the final commit of a
  revocation or a disconnection. Since the parameterless commit of librdkafka never lowers a committed offset, every commit specifies the
  offsets that aren't committed yet. With the auto-commit enabled, all the commits are left to librdkafka. The commit lock is taken before
  the assignment lock, which isn't held while waiting for the broker.
  Consumer and producer settings are fluent builders, such as `KafkaConsumerConfigurationBuilder`, that produce immutable configuration
  records validated on build.
- **Silverback.Integration.MQTT** follows the same structure, with MQTTnet behind `IMqttNetClientFactory`/`IMqttClientWrapper`. The
  messages are distributed to a fixed number of `ConsumerChannel`s, which last as long as the consumer. The `ConsumerChannelsManager` keeps
  the messages that were read and aren't resolved yet, i.e. neither committed nor skipped. A stop, a rollback or a disconnection ends the
  current incarnation of a channel, and the next one starts only once all its processing has completed. Since MQTT can't seek, it first
  replays the unresolved messages of the channel, in the order they were received, unless the connection ended: a persistent session
  delivers them again. The client connects again after a lost connection only once all the processing has completed. The connections are
  numbered, for a late event of an old one to be ignored.

  Each connection has its own `ConsumerSession`, which ends with it. The `DeliveryLedger` reports the resolved messages to the
  `ConsumerChannelsManager`, which marks them in the session, and nothing else in the pipeline acknowledges a message. The session sends
  the acknowledgments one at a time, in the order the messages of all the channels were received, and each one waits for the earlier
  messages to be resolved. Nobody else waits for an acknowledgment to be sent, except whoever stops or disposes the consumer or ends the
  connection. An acknowledgment that can't be sent ends the session at once, so that nothing is sent past it, and the connection is closed
  and handled as a lost one.
- **Storage.** `Silverback.Storage.Relational` is the base for `PostgreSql` and `Sqlite`, while `EntityFramework` builds on it through
  `DbContext`. `Memory` provides in-memory implementations. Together they implement the outbox, the Kafka offset store and the locks.

## Testing packages

These packages ship to users, so a bug in the mocks is a user-facing bug.

- `UseMockedKafka()` replaces the Confluent builders with an in-memory broker: topics and partitions, consumer groups with rebalance
  strategies (`Mocks/Rebalance`) and transactions.
- `UseMockedMqtt()` does the same for MQTT.
- `ITestingHelper` and the broker-specific `IKafkaTestingHelper`/`IMqttTestingHelper` expose helpers such as
  `WaitUntilAllMessagesAreConsumedAsync`.

The E2E tests in `tests/Silverback.Integration.Tests.E2E` run against these mocks. Only the PostgreSQL storage tests among them, tagged
`Dependency=Docker`, need Docker. Kafka tests derive from `TestHost/KafkaTests`, which provides `Host`, `Helper`, `DefaultTopic` and
`DefaultConsumerGroup`. MQTT tests derive from `MqttTests`. `E2ETests` itself has no `Type` trait, so a class that derives directly from it
must declare `[Trait("Type", "E2E")]` to be selectable with `--filter "Type=E2E"`. No CI filter uses the trait, and `coverage.ps1 -UnitOnly`
leaves out the E2E tests by namespace.
