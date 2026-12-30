# Broker-agnostic integration without a lowest common denominator

`Silverback.Integration` is the bridge between the bus and the message brokers. It's meant to be general enough that more brokers
can be added in the future, but Silverback's value comes from what each broker does best: for Kafka, its throughput, partitioning and
buffering. We decided that the integration layer stays broker-agnostic, but never by giving up a broker's native strengths. The
abstractions define the contract (what consuming, committing, producing and error handling mean to the user) and each broker meets that
contract in its own way. Kafka and MQTT, which differ a lot, are the check that the abstractions are general: a change that fits only
one of them, or forces one of them to behave like the other, means the abstraction is wrong.

## Considered Options

- **One uniform abstraction, the lowest common denominator.** Every broker behaves the same way behind the abstraction. Rejected because
  it caps each broker at what the weakest one supports: Kafka would lose its per-partition parallelism and batching to fit MQTT, and the
  users would lose the reason to choose Silverback for Kafka.
- **Separate per-broker stacks with nothing shared.** Each broker gets its own pipeline, error handling, sequences and storage. Rejected
  because the users would learn a different model per broker, every feature (outbox, error policies, chunking, encryption) would be
  implemented and fixed once per broker, and a new broker would start from scratch.

## Consequences

- The shared code defines what happens, not how the broker does it. For example, consumer commits differ by broker behind the same
  consumer abstraction: Kafka commits per partition and only the contiguous prefix of resolved offsets, while MQTT acknowledges the
  messages of a client in the order they were received, each once it and all the earlier ones are resolved.
- A broker may offer features and settings the others lack, exposed through its own configuration and APIs rather than forced into the
  shared ones.
- A change to the abstractions is checked against both Kafka and MQTT before it's accepted.
