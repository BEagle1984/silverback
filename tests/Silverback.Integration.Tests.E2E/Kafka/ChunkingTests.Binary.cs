// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ChunkingTests
{
    [Fact]
    public async Task Chunking_ShouldProduceAndConsumeChunkedBinaryMessage()
    {
        BinaryMessage message1 = new()
        {
            Content = BytesUtil.GetRandomStream(25),
            ContentType = "application/pdf"
        };

        BinaryMessage message2 = new()
        {
            Content = BytesUtil.GetRandomStream(30),
            ContentType = "text/plain"
        };

        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<BinaryMessage>(endpoint => endpoint.ProduceTo(DefaultTopicName).EnableChunking(10)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(message1);
        await publisher.PublishAsync(message2);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.RawOutboundEnvelopes.Count.ShouldBe(6);
        Helper.Spy.RawOutboundEnvelopes.ForEach(envelope => envelope.RawMessage.ReReadAll()!.Length.ShouldBeLessThanOrEqualTo(10));
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.ForEach(envelope => envelope.Message.ShouldBeOfType<BinaryMessage>());

        receivedFiles.Count.ShouldBe(2);
        receivedFiles.ShouldBe(new[] { message1.Content.ReReadAll(), message2.Content.ReReadAll() });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chunking_ShouldProduceAndConsumeUnreadBytesOnly_WhenStreamIsEmptyOrAlreadyRead(bool alwaysAddHeaders)
    {
        BinaryMessage emptyMessage = new()
        {
            Content = new MemoryStream()
        };

        BinaryMessage readToEndMessage = new()
        {
            Content = BytesUtil.GetRandomStream(25)
        };
        readToEndMessage.Content.Position = readToEndMessage.Content.Length;

        byte[] partiallyReadContent = BytesUtil.GetRandomBytes(25);
        BinaryMessage partiallyReadMessage = new()
        {
            Content = new MemoryStream(partiallyReadContent)
        };
        partiallyReadMessage.Content.Position = 20;

        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<BinaryMessage>(endpoint => endpoint.ProduceTo(DefaultTopicName).EnableChunking(10, alwaysAddHeaders)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(emptyMessage);
        await publisher.PublishAsync(readToEndMessage);
        await publisher.PublishAsync(partiallyReadMessage);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.RawOutboundEnvelopes.Count.ShouldBe(3);
        Helper.Spy.RawOutboundEnvelopes[1].Headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.ChunksCount, "1"));
        Helper.Spy.RawOutboundEnvelopes[1].Headers.ShouldContain(new MessageHeader(DefaultMessageHeaders.IsLastChunk, "True"));
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
        Helper.Spy.InboundEnvelopes.ForEach(envelope => envelope.Message.ShouldBeOfType<BinaryMessage>());

        receivedFiles.Count.ShouldBe(3);
        receivedFiles[0].ShouldBeEmpty();
        receivedFiles[1].ShouldBeEmpty();
        receivedFiles[2].ShouldBe(partiallyReadContent[20..]);

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chunking_ShouldProduceAndConsumeBinaryMessageWithoutChunking_WhenContentIsNull(bool alwaysAddHeaders)
    {
        TestingCollection<BinaryMessage> receivedMessages = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<BinaryMessage>(endpoint => endpoint.ProduceTo(DefaultTopicName).EnableChunking(10, alwaysAddHeaders)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedMessages.Add(binaryMessage);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(new BinaryMessage { Content = null });
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        IOutboundEnvelope outboundEnvelope = Helper.Spy.RawOutboundEnvelopes.ShouldHaveSingleItem();
        outboundEnvelope.RawMessage.ShouldBeNull();
        outboundEnvelope.Headers.GetValue(DefaultMessageHeaders.ChunkIndex).ShouldBeNull();
        DefaultTopic.GetAllMessages().ShouldHaveSingleItem().Value.ShouldBeNull();

        receivedMessages.ShouldHaveSingleItem().Content.ShouldBeNull();
    }

    [Fact]
    public async Task Chunking_ShouldConsumeChunkedBinaryMessageWithIsLastChunkHeader()
    {
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            byte[] rawMessage = Encoding.UTF8.GetBytes($"Long message {i}");

            await producer.RawProduceAsync(
                [.. rawMessage.Take(5)],
                HeadersHelper.GetChunkHeaders("1", 0, false));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(5).Take(5)],
                HeadersHelper.GetChunkHeaders("1", 1));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(10)],
                HeadersHelper.GetChunkHeaders("1", 2, true));
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedFiles.Count.ShouldBe(3);
        receivedFiles[0].ShouldBe(Encoding.UTF8.GetBytes("Long message 1"));
        receivedFiles[1].ShouldBe(Encoding.UTF8.GetBytes("Long message 2"));
        receivedFiles[2].ShouldBe(Encoding.UTF8.GetBytes("Long message 3"));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeChunkedBinaryMessageWithChunksCountHeader()
    {
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            byte[] rawMessage = Encoding.UTF8.GetBytes($"Long message {i}");

            await producer.RawProduceAsync(
                [.. rawMessage.Take(3)],
                HeadersHelper.GetChunkHeaders("1", 0, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(3).Take(3)],
                HeadersHelper.GetChunkHeaders("1", 1, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(6)],
                HeadersHelper.GetChunkHeaders("1", 2, 3));
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedFiles.Count.ShouldBe(3);
        receivedFiles[0].ShouldBe(Encoding.UTF8.GetBytes("Long message 1"));
        receivedFiles[1].ShouldBe(Encoding.UTF8.GetBytes("Long message 2"));
        receivedFiles[2].ShouldBe(Encoding.UTF8.GetBytes("Long message 3"));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeChunkedBinaryMessageWithMessageIdHeader()
    {
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            byte[] rawMessage = Encoding.UTF8.GetBytes($"Long message {i}");

            await producer.RawProduceAsync(
                [.. rawMessage.Take(3)],
                HeadersHelper.GetChunkHeaders("1", 0, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(3).Take(3)],
                HeadersHelper.GetChunkHeaders("1", 1, 3));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(6)],
                HeadersHelper.GetChunkHeaders("1", 2, 3));
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedFiles.Count.ShouldBe(3);
        receivedFiles[0].ShouldBe(Encoding.UTF8.GetBytes("Long message 1"));
        receivedFiles[1].ShouldBe(Encoding.UTF8.GetBytes("Long message 2"));
        receivedFiles[2].ShouldBe(Encoding.UTF8.GetBytes("Long message 3"));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeChunkedBinaryMessageWithMessageTypeHeader()
    {
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            byte[] rawMessage = Encoding.UTF8.GetBytes($"Long message {i}");

            await producer.RawProduceAsync(
                [.. rawMessage.Take(3)],
                HeadersHelper.GetChunkHeaders("1", 0, 3, typeof(BinaryMessage)));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(3).Take(3)],
                HeadersHelper.GetChunkHeaders("1", 1, 3, typeof(BinaryMessage)));
            await producer.RawProduceAsync(
                [.. rawMessage.Skip(6)],
                HeadersHelper.GetChunkHeaders("1", 2, 3, typeof(BinaryMessage)));
        }

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedFiles.Count.ShouldBe(3);
        receivedFiles[0].ShouldBe(Encoding.UTF8.GetBytes("Long message 1"));
        receivedFiles[1].ShouldBe(Encoding.UTF8.GetBytes("Long message 2"));
        receivedFiles[2].ShouldBe(Encoding.UTF8.GetBytes("Long message 3"));

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(9);
    }

    [Fact]
    public async Task Chunking_ShouldIgnoreDuplicatedChunksInBinaryMessage()
    {
        byte[] rawMessage1 = Encoding.UTF8.GetBytes("Message 1");
        byte[] rawMessage2 = Encoding.UTF8.GetBytes("Message 2");
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.RawProduceAsync(
            [.. rawMessage1.Take(3)],
            HeadersHelper.GetChunkHeaders("6", 0));
        await producer.RawProduceAsync(
            [.. rawMessage1.Take(3)],
            HeadersHelper.GetChunkHeaders("6", 0));
        await producer.RawProduceAsync(
            [.. rawMessage1.Take(3)],
            HeadersHelper.GetChunkHeaders("6", 0));
        await producer.RawProduceAsync(
            [.. rawMessage1.Skip(3).Take(3)],
            HeadersHelper.GetChunkHeaders("6", 1));
        await producer.RawProduceAsync(
            [.. rawMessage1.Skip(6)],
            HeadersHelper.GetChunkHeaders("6", 2, true));

        await producer.RawProduceAsync(
            [.. rawMessage2.Take(3)],
            HeadersHelper.GetChunkHeaders("1", 0, 3));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(3).Take(3)],
            HeadersHelper.GetChunkHeaders("1", 1, 3));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(3).Take(3)],
            HeadersHelper.GetChunkHeaders("1", 1, 3));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(6)],
            HeadersHelper.GetChunkHeaders("1", 2, 3));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(6)],
            HeadersHelper.GetChunkHeaders("1", 2, 3));

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(4);
        receivedFiles.Count.ShouldBe(2);
        receivedFiles.ShouldBe(new[] { rawMessage1, rawMessage2 });

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(10);
    }

    [Fact]
    public async Task Chunking_ShouldConsumeBinaryMessagesConcurrently_WhenProducedToMultiplePartitions()
    {
        byte[] rawMessage1 = BytesUtil.GetRandomBytes(30);
        byte[] rawMessage2 = BytesUtil.GetRandomBytes(30);
        byte[] rawMessage3 = BytesUtil.GetRandomBytes(30);

        int receivedFilesCount = 0;
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<BinaryMessage>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpyAndSubscriber());

        void HandleMessage(BinaryMessage binaryMessage)
        {
            Interlocked.Increment(ref receivedFilesCount);
            receivedFiles.Add(binaryMessage.Content.ReadAll());
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        await producer.RawProduceAsync(
            [.. rawMessage1.Take(10)],
            HeadersHelper.GetChunkHeaders("1", 0, 3));
        await producer.RawProduceAsync(
            [.. rawMessage1.Skip(10).Take(10)],
            HeadersHelper.GetChunkHeaders("1", 1, 3));
        await producer.RawProduceAsync(
            [.. rawMessage2.Take(10)],
            HeadersHelper.GetChunkHeaders("2", 0));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(10).Take(10)],
            HeadersHelper.GetChunkHeaders("2", 1));
        await producer.RawProduceAsync(
            [.. rawMessage3.Take(10)],
            HeadersHelper.GetChunkHeaders("3", 0));
        await producer.RawProduceAsync(
            [.. rawMessage3.Skip(10).Take(10)],
            HeadersHelper.GetChunkHeaders("3", 1));

        await AsyncTestingUtil.WaitAsync(() => receivedFilesCount == 3);

        receivedFilesCount.ShouldBe(3);
        receivedFiles.ShouldBeEmpty();

        await producer.RawProduceAsync(
            [.. rawMessage3.Skip(20)],
            HeadersHelper.GetChunkHeaders("3", 2, true));
        await producer.RawProduceAsync(
            [.. rawMessage2.Skip(20)],
            HeadersHelper.GetChunkHeaders("2", 2, true));
        await producer.RawProduceAsync(
            [.. rawMessage1.Skip(20)],
            HeadersHelper.GetChunkHeaders("1", 2, 3));

        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        receivedFilesCount.ShouldBe(3);
        receivedFiles.Count.ShouldBe(3);
        receivedFiles.ShouldBe([rawMessage1, rawMessage2, rawMessage3], true);
    }

    [Fact]
    public async Task Chunking_ShouldProduceAndConsumeSingleChunkBinaryMessage()
    {
        BinaryMessage message1 = new() { Content = BytesUtil.GetRandomStream(8), ContentType = "application/pdf" };
        BinaryMessage message2 = new() { Content = BytesUtil.GetRandomStream(8), ContentType = "text/plain" };
        TestingCollection<byte[]?> receivedFiles = [];

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<BinaryMessage>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .EnableChunking(10)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<BinaryMessage>(HandleMessage)
            .AddIntegrationSpyAndSubscriber());

        void HandleMessage(BinaryMessage binaryMessage) => receivedFiles.Add(binaryMessage.Content.ReadAll());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.PublishAsync(message1);
        await publisher.PublishAsync(message2);
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.GetConsumerForEndpoint(DefaultTopicName).StatusInfo.ConsumedMessagesCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);

        receivedFiles.Count.ShouldBe(2);
        receivedFiles[0].ShouldBe(message1.Content.ReReadAll());
        receivedFiles[1].ShouldBe(message2.Content.ReReadAll());

        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }
}
