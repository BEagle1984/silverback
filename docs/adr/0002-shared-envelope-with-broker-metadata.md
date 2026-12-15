# One shared envelope with broker-owned metadata

Some of a message's data exists only for one broker: the message key and the timestamp in Kafka, the response topic and the correlation
data in MQTT. We decided that there is a single envelope type per direction, shared by all the brokers, and that it carries a metadata
object defined by the broker's package. `Silverback.Integration` only knows the abstract base types `InboundMetadata` and
`OutboundMetadata`, which name no concept of a single broker, while the broker packages offer the typed access (`envelope.Kafka`,
`envelope.Mqtt`), which throws for a message of another broker. The type of the message key isn't part of the envelope type: it's declared
on the endpoint and checked when the key is read.

## Considered Options

- **Message headers with a reserved prefix.** The broker's data travels as internal headers. Rejected because it's text only, so it damages
  binary keys, and because data that isn't a header has to be filtered out wherever the headers are used.
- **An envelope type per broker, with the key type as a type parameter** (`IKafkaInboundEnvelope<TMessage, TKey>`). Rejected because the
  subscribers are selected by envelope type: a subscriber that declares the wrong key type is skipped without an error as soon as another
  subscriber handles the message. A missing key of a value type would also read as its default value, and each broker would need its own
  envelopes, factories and test builders.
- **The metadata type as a type parameter of the shared envelope** (`IInboundEnvelope<TMessage, TMetadata>`). Rejected because the publish
  callbacks, the behaviors and the error policies don't know the broker at compile time, so the untyped access is needed anyway, and a
  subscriber typed for the wrong broker is skipped in the same way. It can still be added without a breaking change.

## Consequences

- A wrong key type, or the metadata of the wrong broker, shows up as an exception at run time and not as a compile error.
- A subscriber can't select the messages of one broker through its parameter type.
- The metadata is also what the transactional outbox stores next to the message, so its properties are part of the storage format.
