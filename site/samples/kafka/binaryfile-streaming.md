---
uid: sample-kafka-binaryfile
description: "Sample that transfers large files through Kafka as binary messages, streaming a FileStream without loading it into memory and mapping a filename header."
---

# Kafka - File Streaming

This sample demonstrates how to deal with raw binary contents and large messages, to transfer some files through Kafka.

## What This Sample Shows

- Producing a file as a `BinaryMessage` that wraps the `FileStream`, so that the file is never entirely loaded into memory.
- Extending `BinaryMessage` with a custom property mapped to a header (`x-filename`) via the `[Header]` attribute.
- Splitting the files into chunks of 512 kB with `EnableChunking` and producing them to a fixed partition, keeping the chunks contiguous.
- Manually assigning all partitions on the consumer side, to avoid a rebalance in the middle of a sequence of chunks.
- Streaming the consumed content straight to a file (without batch processing, `AllowStreaming` or `ProcessAllPartitionsTogether`, which would load the whole file into memory, see <xref:consuming-chunking#buffered-or-incremental-processing>) and retrying the whole chunks sequence up to 5 times in case of error.

## How to Run

Start the infrastructure as described in <xref:samples>, then run the two applications from the repository root.

```bash
dotnet run --project ./samples/Kafka/BinaryFileStreaming.Producer/.
dotnet run --project ./samples/Kafka/BinaryFileStreaming.Consumer/.
```

The producer exposes a Swagger UI at the `/swagger` path of the address it logs at startup. Use it to call the `binary-file` or `custom-binary-file` endpoint, passing the path of a local file.

> [!Note]
> The producer's launch profile binds to port `0`, so a free port is picked at every start. Look for the `Now listening on` line in the console output to find the address.

The consumer saves the received files into a `temp` folder, two levels above its working directory (`samples/temp` when run from the project folder).

## Producer

The producer exposes two REST API that receive the path of a local file to be streamed. The second API uses a custom `BinaryMessage` to forward further metadata (the file name in this example).

# [Startup](#tab/producer-startup)
[!code-csharp[Producer.Startup](../../../samples/Kafka/BinaryFileStreaming.Producer/Startup.cs)]
# [BrokerClientsConfigurator](#tab/producer-endpoints)
[!code-csharp[Producer.BrokerClientsConfigurator](../../../samples/Kafka/BinaryFileStreaming.Producer/BrokerClientsConfigurator.cs)]
# [CustomBinaryFileMessage](#tab/producer-custom-message)
[!code-csharp[Producer.CustomBinaryFileMessage](../../../samples/Kafka/BinaryFileStreaming.Producer/Messages/CustomBinaryMessage.cs)]
# [API Controller](#tab/producer-controller)
[!code-csharp[Producer.ProducerController](../../../samples/Kafka/BinaryFileStreaming.Producer/Controllers/ProducerController.cs)]
***

_Full source code: https://github.com/BEagle1984/silverback/tree/main/samples/Kafka/BinaryFileStreaming.Producer_

## Consumer

The consumer simply streams the file to a temporary folder in the local file system.

# [Startup](#tab/consumer-startup)
[!code-csharp[Consumer.Startup](../../../samples/Kafka/BinaryFileStreaming.Consumer/Startup.cs)]
# [BrokerClientsConfigurator](#tab/consumer-endpoints)
[!code-csharp[Consumer.BrokerClientsConfigurator](../../../samples/Kafka/BinaryFileStreaming.Consumer/BrokerClientsConfigurator.cs)]
# [CustomBinaryFileMessage](#tab/consumer-custom-message)
[!code-csharp[Consumer.CustomBinaryFileMessage](../../../samples/Kafka/BinaryFileStreaming.Consumer/Messages/CustomBinaryMessage.cs)]
# [Subscriber](#tab/consumer-subscriber)
[!code-csharp[Consumer.BinaryFileSubscriber](../../../samples/Kafka/BinaryFileStreaming.Consumer/Subscribers/BinaryFileSubscriber.cs)]
***

_Full source code: https://github.com/BEagle1984/silverback/tree/main/samples/Kafka/BinaryFileStreaming.Consumer_

## Additional Resources

- <xref:serialization>
- <xref:deserialization>
- <xref:producing-chunking>
- <xref:consuming-chunking>
- <xref:producing-headers>
- <xref:kafka-partitioning>
