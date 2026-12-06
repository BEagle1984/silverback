---
uid: deserialization
description: "Deserialize consumed messages with System.Text.Json, Newtonsoft.Json, Avro, Protobuf, raw binary or string payloads, or write a custom deserializer."
---

# Deserializing the Consumed Messages

The message payload received from the broker needs to be deserialized from a byte array into the target message type before it can be processed by the subscribers. By default, Silverback uses `System.Text.Json` to deserialize the message payload. This can be customized by tweaking the deserializer settings, using another one of the built-in deserializers or implementing a custom deserializer.

The deserializer determines the type of the message that is published to the subscribers. A subscriber can take either the message itself or the <xref:Silverback.Messaging.Messages.IInboundEnvelope`1> wrapping it, whose type argument is the message type produced by the deserializer (e.g. `IInboundEnvelope<RawMessage<MyMessage>>` for the raw deserializer). Each section below shows the matching subscriber signatures. See also [Handle Messages](xref:consuming#handle-messages) and the [supported parameters](xref:bus#supported-methods-and-parameters).

## JSON

The JSON deserializers produce the message type configured for the endpoint (`MyMessage` in the examples below). The subscribers take either the message or the envelope wrapping it.

```csharp
public class MySubscriber
{
    // The message only
    public async Task HandleAsync(MyMessage message)
    {
        ...
    }

    // The envelope, to access the headers and the other metadata
    public async Task HandleAsync(IInboundEnvelope<MyMessage> envelope)
    {
        ...
    }
}
```

### System.Text.Json

The default deserializer is `System.Text.Json`. It is used to deserialize the message payload from a JSON string. The deserializer settings can be customized using the `Configure` method. When called multiple times, each call applies its changes on top of the previous ones.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeJson(deserializer => deserializer
                    .Configure(
                        options =>
                        {
                            options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                        })))));
```

#### Source Generation

The deserializer can use the metadata generated at compile time by the [System.Text.Json source generator](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation) instead of runtime reflection. Declare a `JsonSerializerContext` listing the message types and pass it to the `UseJsonSerializerContext` method.

```csharp
[JsonSerializable(typeof(MyMessage))]
[JsonSerializable(typeof(MyOtherMessage))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class MyJsonContext : JsonSerializerContext;
```

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeJson(deserializer => deserializer
                    .UseJsonSerializerContext(MyJsonContext.Default)))));
```

The deserializer uses the context's own options, which for the generated `Default` instance include the settings declared via `[JsonSourceGenerationOptions]`. Calling `Configure` afterwards customizes a copy of these options, for example to combine several contexts in the `TypeInfoResolverChain`. The resolvers are queried in order and the first one providing the metadata for the type wins. All contexts use the same options, so most settings declared via `[JsonSourceGenerationOptions]` on the additional contexts, such as the naming policy, are ignored (see below).

```csharp
.DeserializeJson(deserializer => deserializer
    .UseJsonSerializerContext(MyJsonContext.Default)
    .Configure(options => options.TypeInfoResolverChain.Add(MyOtherJsonContext.Default)))
```

Alternatively, the context can be set as `TypeInfoResolver` (or added to the `TypeInfoResolverChain`) in the `Configure` method. In this case, most settings declared via `[JsonSourceGenerationOptions]`, such as the naming policy, the ignore conditions or the case insensitivity, are ignored, because they apply only to the context's own `Options`, and have to be set in `Configure` as well. The same applies to the `Converters`, which have to be added to `options.Converters`. Only `UseStringEnumConverter` is part of the generated metadata and still applies.

```csharp
.DeserializeJson(deserializer => deserializer
    .Configure(
        options =>
        {
            options.TypeInfoResolver = MyJsonContext.Default;
            options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        }))
```

Keep the following in mind:
* Every type the message can be deserialized into must be listed in a context: the type set in the endpoint configuration and, when the `x-message-type` header is used (see [Polymorphic Deserialization](#polymorphic-deserialization)), every type the header may point to. Otherwise the deserializer throws a `NotSupportedException`. To fall back to reflection for the types not listed, add a `DefaultJsonTypeInfoResolver` at the end of the `TypeInfoResolverChain`.
* This reduces the reflection used for the deserialization, but doesn't make Silverback compatible with trimming or Native AOT. The type in the `x-message-type` header, for example, is still resolved via reflection.

### Newtonsoft.Json

Silverback also provides a deserializer based on `Newtonsoft.Json`. It is found in the [Silverback.Integration.Newtonsoft](https://www.nuget.org/packages/Silverback.Integration.Newtonsoft/) package and can be enabled by calling the `DeserializeJsonUsingNewtonsoft` method.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeJsonUsingNewtonsoft())));
```

Optionally, the deserializer settings can be customized using the `Configure` method. When called multiple times, each call applies its changes on top of the previous ones.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeJsonUsingNewtonsoft(deserializer => deserializer
                    .Configure(
                        settings =>
                        {
                            settings.ContractResolver = new CamelCasePropertyNamesContractResolver();
                        })))));
```

### Polymorphic Deserialization

Using the `WithOptionalMessageTypeHeader` or `WithMandatoryMessageTypeHeader` method, the deserializer can be configured to use the `x-message-type` header to determine the target message type. This allows for polymorphic deserialization, where different message types can be deserialized from the same topic.

For security reasons, this feature is disabled by default.

The messages are published with their actual type, so a subscriber can take the specific type (`MyDerivedMessage` or `IInboundEnvelope<MyDerivedMessage>`) or a base type (`MyBaseMessage` or `IInboundEnvelope<MyBaseMessage>`) to receive all of them.

To handle polymorphic nested properties, you have instead to rely on the serializer built-in functionality (e.g., `TypeNameHandling` in `Newtonsoft.Json`). 

### Schema Registry

To integrate with Confluent Schema Registry, you can use the dedicated JSON deserializer designed for schema registry support found in the [Silverback.Integration.Kafka.SchemaRegistry](https://www.nuget.org/packages/Silverback.Integration.Kafka.SchemaRegistry/) package. This uses the Confluent deserializer under the hood, which in turn uses `Newtonsoft.Json`.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeJsonUsingSchemaRegistry(deserializer => deserializer
                    .ConnectToSchemaRegistry("http://localhost:4242")
                    .Configure(config => config.UseLatestVersion())))));
```

> [!Note]
> To learn more about the schema registry support, refer to the <xref:kafka-schema-registry-deserializer> guide.

## Raw

The raw deserializer is not a traditional deserializer. Instead, it leaves the message payload as-is, returning the original byte array or stream. This is particularly useful when the payload is already a byte array or a stream and does not require transformation.

When consuming raw messages the consumer will provide one of the following types:
* <xref:Silverback.Messaging.Messages.RawMessage>
* <xref:Silverback.Messaging.Messages.RawMessage`1>
* A custom class derived from <xref:Silverback.Messaging.Messages.RawMessage>

The generic type parameter in <xref:Silverback.Messaging.Messages.RawMessage`1> is used solely for message routing purposes, ensuring that the message is delivered to the correct subscribers, just as a custom derived class would.

When the consumer endpoint is configured to route a <xref:Silverback.Messaging.Messages.RawMessage> or a derived class, the raw deserializer is used by default.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<RawMessage<MyMessage>>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

The subscribers take either the <xref:Silverback.Messaging.Messages.RawMessage`1> or the envelope wrapping it. The type argument of the envelope is the `RawMessage<MyMessage>` itself, because `MyMessage` is just the discriminator: the payload is never deserialized into it, so an `IInboundEnvelope<MyMessage>` subscriber doesn't receive the raw messages.

```csharp
public class MySubscriber
{
    // The message only
    public async Task HandleAsync(RawMessage<MyMessage> message)
    {
        byte[]? content = await message.ToByteArrayAsync();
        ...
    }

    // The envelope, to access the headers and the other metadata
    public async Task HandleAsync(IInboundEnvelope<RawMessage<MyMessage>> envelope)
    {
        Stream? content = envelope.Message?.Content;
        ...
    }
}
```

A subscriber taking the non-generic <xref:Silverback.Messaging.Messages.RawMessage> (or `IInboundEnvelope<RawMessage>`) receives the raw messages of all discriminators.

### Binary

The binary deserializer is similar to the raw deserializer but supports the `x-message-type` header, meaning that these messages can be mixed with other (JSON-deserialized) messages on the same topic and Silverback will be able to discriminate them.

When consuming binary messages use:
* <xref:Silverback.Messaging.Messages.BinaryMessage>
* A custom class derived from <xref:Silverback.Messaging.Messages.BinaryMessage>
* A custom class implementing <xref:Silverback.Messaging.Messages.IBinaryMessage>

When the consumer endpoint is configured to route a type implementing <xref:Silverback.Messaging.Messages.IBinaryMessage>, the binary deserializer is used by default.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyBinaryMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

The subscribers take either the message (`MyBinaryMessage`) or the envelope wrapping it (`IInboundEnvelope<MyBinaryMessage>`). A subscriber taking <xref:Silverback.Messaging.Messages.IBinaryMessage> (or `IInboundEnvelope<IBinaryMessage>`) receives all the binary messages.

```csharp
public class MySubscriber
{
    // The message only
    public async Task HandleAsync(MyBinaryMessage message)
    {
        Stream? content = message.Content;
        ...
    }

    // The envelope, to access the headers and the other metadata
    public async Task HandleAsync(IInboundEnvelope<MyBinaryMessage> envelope)
    {
        Stream? content = envelope.Message?.Content;
        ...
    }
}
```

## String

The string deserializer decodes a byte array into a raw string.

To consume a string message, use one of the following types:
* <xref:Silverback.Messaging.Messages.StringMessage>
* <xref:Silverback.Messaging.Messages.StringMessage`1>
* A custom class derived from <xref:Silverback.Messaging.Messages.StringMessage>

The generic type parameter in <xref:Silverback.Messaging.Messages.StringMessage`1> is used solely for message routing purposes, ensuring that the message is delivered to the correct subscribers, just as a custom derived class would.

When the consumer endpoint is configured to route a <xref:Silverback.Messaging.Messages.StringMessage> or a derived class, the string deserializer is used by default.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<StringMessage<MyMessage>>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic"))));
```

As with the raw messages, the subscribers take either the <xref:Silverback.Messaging.Messages.StringMessage`1> or the envelope wrapping it, whose type argument is the `StringMessage<MyMessage>` itself (not `MyMessage`). A subscriber taking the non-generic <xref:Silverback.Messaging.Messages.StringMessage> (or `IInboundEnvelope<StringMessage>`) receives the string messages of all discriminators.

```csharp
public class MySubscriber
{
    // The message only
    public async Task HandleAsync(StringMessage<MyMessage> message)
    {
        string? content = message.Content;
        ...
    }

    // The envelope, to access the headers and the other metadata
    public async Task HandleAsync(IInboundEnvelope<StringMessage<MyMessage>> envelope)
    {
        string? content = envelope.Message?.Content;
        ...
    }
}
```

The default encoding is UTF-8, but it can be customized using the `WithEncoding` method.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<StringMessage<MyMessage>>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .ConsumeStrings(deserializer => deserializer
                    .WithEncoding(MessageEncoding.Unicode)))));
```

## Avro

To deserialize Avro formatted messages you can use the Avro deserializer found in the [Silverback.Integration.Kafka.SchemaRegistry](https://www.nuget.org/packages/Silverback.Integration.Kafka.SchemaRegistry/) package. This deserializer is based on the Confluent Avro deserializer and requires a schema registry.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeAvro(deserializer => deserializer
                    .ConnectToSchemaRegistry("http://localhost:4242")))));
```

As with [JSON](#json), the subscribers take either the message (`MyMessage`) or the envelope wrapping it (`IInboundEnvelope<MyMessage>`).

> [!Note]
> The C# message models can be generated from an Avro schema using [AvroGen](https://www.nuget.org/packages/Confluent.Apache.Avro.AvroGen/).

> [!Note]
> To learn more about the schema registry support, refer to the <xref:kafka-schema-registry-deserializer> guide.

## Protobuf

To deserialize Protobuf messages you can use the Protobuf deserializer found in the [Silverback.Integration.Kafka.SchemaRegistry](https://www.nuget.org/packages/Silverback.Integration.Kafka.SchemaRegistry/) package. This deserializer is based on the Confluent Protobuf deserializer and requires a schema registry.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeProtobuf(deserializer => deserializer
                    .ConnectToSchemaRegistry("http://localhost:4242")))));
```

As with [JSON](#json), the subscribers take either the message (`MyMessage`) or the envelope wrapping it (`IInboundEnvelope<MyMessage>`).

> [!Note]
> To learn more about the schema registry support, refer to the <xref:kafka-schema-registry-deserializer> guide.

## Custom Deserializer

To implement a custom deserializer, create a class implementing the <xref:Silverback.Messaging.Serialization.IMessageDeserializer> interface.

```csharp
public class MyCustomDeserializer : IMessageDeserializer
{
    public ValueTask<DeserializedMessage> DeserializeAsync(Stream? messageStream, MessageHeaderCollection headers, ConsumerEndpoint endpoint)
    {
        // Implement the deserialization logic here
    }
}
```

The custom deserializer can be plugged in calling the `DeserializeUsing` method.

```csharp
services.AddSilverback()
    .WithConnectionToMessageBroker(options => options.AddKafka())
    .AddKafkaClients(clients => clients
        .WithBootstrapServers("PLAINTEXT://localhost:9092")
        .AddConsumer("consumer1", consumer => consumer
            .Consume<MyMessage>("endpoint1", endpoint => endpoint
                .ConsumeFrom("my-topic")
                .DeserializeUsing(new MyCustomDeserializer()))));
```

The message is published with the type returned in the <xref:Silverback.Messaging.Serialization.DeserializedMessage>, so the subscribers take either a message of that type (or a base type) or the envelope wrapping it (e.g. `IInboundEnvelope<MyMessage>`).

## Additional Resources

- [API Reference](xref:Silverback)
- <xref:samples>
- <xref:serialization> guide
