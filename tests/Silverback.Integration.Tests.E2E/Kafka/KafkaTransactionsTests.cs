// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Transactions;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class KafkaTransactionsTests : KafkaTests
{
    public KafkaTransactionsTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task KafkaTransactions_ShouldProduceInTransaction()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction())
        {
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());

            // Not committed yet, so we expect no message to be consumed
            await Helper.WaitUntilAllMessagesAreConsumedAsync();
            Helper.Spy.OutboundEnvelopes.Count.ShouldBe(3);
            Helper.Spy.InboundEnvelopes.Count.ShouldBe(0);

            transaction.Commit();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldProduceInTransaction_WhenEndpointHasFriendlyName()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<IIntegrationEvent>("friendly", endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction())
        {
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());

            transaction.Commit();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldProduceInTransaction_WhenEndpointHasFriendlyNameAndTransactionalIdSuffix()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<IIntegrationEvent>("friendly", endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction("suffix-1"))
        {
            await publisher.PublishEventAsync(new TestEventOne());

            transaction.Commit();
        }

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction("suffix-2"))
        {
            await publisher.PublishEventAsync(new TestEventOne());

            transaction.Commit();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);

        Host.ServiceProvider.GetRequiredService<IProducerCollection>().ShouldHaveSingleItem();
        Helper.GetProducerForEndpoint("friendly").ShouldBeOfType<KafkaTransactionalProducer>();
    }

    [Fact]
    public async Task KafkaTransactions_ShouldProduceInTransactionToMultipleTopics()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("topic1"))
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("topic2")))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic1"))
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("topic2"))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction())
        {
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventTwo());
            await publisher.PublishEventAsync(new TestEventOne());

            // Not committed yet, so we expect no message to be consumed
            await Helper.WaitUntilAllMessagesAreConsumedAsync();
            Helper.Spy.OutboundEnvelopes.Count.ShouldBe(3);
            Helper.Spy.InboundEnvelopes.Count.ShouldBe(0);

            transaction.Commit();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldRollbackProduce()
    {
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction dummy = publisher.InitKafkaTransaction())
        {
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());

            // No commit means an implicit abort
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(3);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldCreateTransactionPerConsumedPartition()
    {
        const int batchSize = 10;
        const int partitionsPerTopic = 3;
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsPerTopic)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(
                        "output",
                        eventTwo => int.Parse(eventTwo!.ContentEventTwo!, CultureInfo.InvariantCulture))))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(
                        "input1",
                        eventOne => int.Parse(eventOne!.ContentEventOne!, CultureInfo.InvariantCulture)))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(
                        "input2",
                        eventOne => int.Parse(eventOne!.ContentEventOne!, CultureInfo.InvariantCulture))))
                .AddConsumer(consumer => consumer
                    .WithGroupId("input")
                    .Consume(endpoint => endpoint.ConsumeFrom("input1", "input2").EnableBatchProcessing(batchSize)))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleInputBatch)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput)
            .AddIntegrationSpy());

        async ValueTask HandleInputBatch(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

            await foreach (TestEventOne eventOne in batch)
            {
                await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = eventOne.ContentEventOne });
                Interlocked.Increment(ref processedInputMessages);
            }

            transaction.Commit();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        // Publish incomplete batches (1 message missing) to each partition
        for (int i = 0; i < batchSize - 1; i++)
        {
            for (int partition = 0; partition < partitionsPerTopic; partition++)
            {
                // The input and output topics are co-partitioned to ensure that each transaction is limited to a single partition to simplify the test
                await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = partition.ToString(CultureInfo.InvariantCulture) });
            }
        }

        await AsyncTestingUtil.WaitAsync(() => processedInputMessages >= 2 * partitionsPerTopic * (batchSize - 1));
        committedOutputMessages.ShouldBe(0);

        // Publish 1 extra message to complete the first 2 batches (1 per topic)
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = (partitionsPerTopic - 1).ToString(CultureInfo.InvariantCulture) });

        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= batchSize * 2);
        await Task.Delay(100);
        committedOutputMessages.ShouldBe(batchSize * 2);

        // Complete all batches
        for (int partition = 0; partition < partitionsPerTopic - 1; partition++)
        {
            await publisher.PublishAsync(new TestEventOne { ContentEventOne = partition.ToString(CultureInfo.InvariantCulture) });
        }

        int expectedOutputMessages = batchSize * partitionsPerTopic * 2;
        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= expectedOutputMessages);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        committedOutputMessages.ShouldBe(expectedOutputMessages);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldCreateTransactionPerConsumedPartition_WhenNotCoPartitioned()
    {
        const int batchSize = 10;
        const int partitionsPerTopic = 3;
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsPerTopic)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input1"))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input2")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("input")
                    .Consume(endpoint => endpoint.ConsumeFrom("input1", "input2").EnableBatchProcessing(batchSize)))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleInputBatch)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput)
            .AddIntegrationSpy());

        async ValueTask HandleInputBatch(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

            await foreach (TestEventOne dummy in batch)
            {
                await publisher.PublishEventAsync(new TestEventTwo());
                Interlocked.Increment(ref processedInputMessages);
            }

            transaction.Commit();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        // Publish incomplete batches (1 message missing) to each partition
        for (int i = 0; i < batchSize - 1; i++)
        {
            for (int partition = 0; partition < partitionsPerTopic; partition++)
            {
                await publisher.PublishEventAsync(new TestEventOne());
            }
        }

        await AsyncTestingUtil.WaitAsync(() => processedInputMessages >= 2 * partitionsPerTopic * (batchSize - 1));
        committedOutputMessages.ShouldBe(0);

        // Publish 1 extra message to complete the first 2 batches (1 per topic)
        await publisher.PublishAsync(new TestEventOne());

        await Task.Delay(500);
        committedOutputMessages.ShouldBeLessThanOrEqualTo(batchSize * 2);

        // Complete all batches
        for (int partition = 0; partition < partitionsPerTopic - 1; partition++)
        {
            await publisher.PublishAsync(new TestEventOne());
        }

        int expectedOutputMessages = batchSize * partitionsPerTopic * 2;
        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= expectedOutputMessages);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(false);
        committedOutputMessages.ShouldBe(expectedOutputMessages);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldCreateSingleTransactionWhenProcessingPartitionsTogether()
    {
        const int batchSize = 10;
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("input")
                    .ProcessAllPartitionsTogether()
                    .Consume(endpoint => endpoint.ConsumeFrom("input").EnableBatchProcessing(batchSize)))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleInputBatch)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput)
            .AddIntegrationSpy());

        async ValueTask HandleInputBatch(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

            await foreach (TestEventOne dummy in batch)
            {
                await publisher.PublishEventAsync(new TestEventTwo());
                Interlocked.Increment(ref processedInputMessages);
            }

            transaction.Commit();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        // Publish incomplete batch (1 message missing)
        for (int i = 0; i < batchSize - 1; i++)
        {
            await publisher.PublishEventAsync(new TestEventOne());
        }

        await AsyncTestingUtil.WaitAsync(() => processedInputMessages >= batchSize - 1);
        await Task.Delay(100);
        committedOutputMessages.ShouldBe(0);

        // Publish 1 extra message to complete the batch
        await publisher.PublishAsync(new TestEventOne());

        int expectedOutputMessages = batchSize;
        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= expectedOutputMessages);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        committedOutputMessages.ShouldBe(expectedOutputMessages);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsToTransactionAndCommit()
    {
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(3)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("input")
                    .SendOffsetsToTransaction()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom("input")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<TestEventOne, IPublisher>(HandleInput)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput)
            .AddIntegrationSpy());

        async ValueTask HandleInput(TestEventOne eventOne, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

            await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = eventOne.ContentEventOne });
            int i = Interlocked.Increment(ref processedInputMessages);

            if (i > 3)
                transaction.Commit();
            else
                transaction.Abort();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());

        // The first 3 messages don't commit the transaction
        await AsyncTestingUtil.WaitAsync(() => processedInputMessages >= 3);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input").ShouldBe(0);

        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());

        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= 3);
        committedOutputMessages.ShouldBe(3);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input").ShouldBe(6);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsToTransactionAndCommit_WhenBatchProcessing()
    {
        const int batchSize = 10;
        const int partitionsPerTopic = 3;
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsPerTopic)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(
                        "output",
                        eventTwo => int.Parse(eventTwo!.ContentEventTwo!, CultureInfo.InvariantCulture))))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(
                        "input1",
                        eventOne => int.Parse(eventOne!.ContentEventOne!, CultureInfo.InvariantCulture)))
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(
                        "input2",
                        eventOne => int.Parse(eventOne!.ContentEventOne!, CultureInfo.InvariantCulture))))
                .AddConsumer(consumer => consumer
                    .WithGroupId("input")
                    .SendOffsetsToTransaction()
                    .Consume(endpoint => endpoint.ConsumeFrom("input1", "input2").EnableBatchProcessing(batchSize)))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleInputBatch)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput)
            .AddIntegrationSpy());

        async ValueTask HandleInputBatch(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();

            await foreach (TestEventOne eventOne in batch)
            {
                await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = eventOne.ContentEventOne });
                Interlocked.Increment(ref processedInputMessages);
            }

            transaction.Commit();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        // Publish incomplete batches (1 message missing) to each partition
        for (int i = 0; i < batchSize - 1; i++)
        {
            for (int partition = 0; partition < partitionsPerTopic; partition++)
            {
                // The input and output topics are co-partitioned to ensure that each transaction is limited to a single partition to simplify the test
                await publisher.PublishEventAsync(new TestEventOne { ContentEventOne = partition.ToString(CultureInfo.InvariantCulture) });
            }
        }

        await AsyncTestingUtil.WaitAsync(() => processedInputMessages >= 2 * partitionsPerTopic * (batchSize - 1));
        committedOutputMessages.ShouldBe(0);

        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input1").ShouldBe(0);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input2").ShouldBe(0);

        // Publish 1 extra message to complete the first 2 batches (1 per topic)
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = (partitionsPerTopic - 1).ToString(CultureInfo.InvariantCulture) });

        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= batchSize * 2);
        await Task.Delay(100);
        committedOutputMessages.ShouldBe(batchSize * 2);
        await AsyncTestingUtil.WaitAsync(() => Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input1") >= batchSize
                                               && Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input2") >= batchSize);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input1").ShouldBe(batchSize);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input2").ShouldBe(batchSize);

        // Complete all batches
        for (int partition = 0; partition < partitionsPerTopic - 1; partition++)
        {
            await publisher.PublishAsync(new TestEventOne { ContentEventOne = partition.ToString(CultureInfo.InvariantCulture) });
        }

        int expectedOutputMessages = batchSize * partitionsPerTopic * 2;
        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= expectedOutputMessages);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        committedOutputMessages.ShouldBe(expectedOutputMessages);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input1").ShouldBe(batchSize * partitionsPerTopic);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input2").ShouldBe(batchSize * partitionsPerTopic);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldProduceIndirectMessagesInTransaction()
    {
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            services
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedKafka())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer
                        .EnableTransactions("transactional-id")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
                .AddDelegateSubscriber<TestEventOne, IIntegrationEvent>(HandleEventOne)
                .AddIntegrationSpyAndSubscriber();
        });

        // Republished messages must share the original IPublisher in order to be part of the same transaction
        static IIntegrationEvent HandleEventOne(TestEventOne message) => new TestEventTwo();

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();

        using (IKafkaTransaction transaction = publisher.InitKafkaTransaction())
        {
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());
            await publisher.PublishEventAsync(new TestEventOne());

            // Not committed yet, so we expect no message to be consumed
            await Helper.WaitUntilAllMessagesAreConsumedAsync();
            Helper.Spy.OutboundEnvelopes.Count.ShouldBe(3);
            Helper.Spy.InboundEnvelopes.Count.ShouldBe(0);

            transaction.Commit();
        }

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsToTransactionAndCommit_WhenReconnectIsTriggeredMeanwhile()
    {
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int processedInputMessages = 0;
        int committedOutputMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .EnableTransactions("transactional-id")
                    .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                .AddProducer(producer => producer
                    .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input")))
                .AddConsumer("input-consumer", consumer => consumer
                    .WithGroupId("input")
                    .SendOffsetsToTransaction()
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom("input")))
                .AddConsumer(consumer => consumer
                    .WithGroupId("output")
                    .Consume<TestEventTwo>(endpoint => endpoint.ConsumeFrom("output"))))
            .AddDelegateSubscriber<TestEventOne, IPublisher>(HandleInput)
            .AddDelegateSubscriber<TestEventTwo>(HandleOutput));

        async ValueTask HandleInput(TestEventOne eventOne, IPublisher publisher)
        {
            Interlocked.Increment(ref processedInputMessages);
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
            await publisher.PublishEventAsync(new TestEventTwo { ContentEventTwo = eventOne.ContentEventOne });
            processing.TrySetResult();
            await releaseProcessing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            transaction.Commit();
        }

        void HandleOutput(TestEventTwo dummy) => Interlocked.Increment(ref committedOutputMessages);

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne());
        await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The client stays connected until the processing completes, which still needs it to send the offsets
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>()
            .Single(consumer => consumer.Name == "input-consumer");
        bool isDisconnecting = false;
        ((BrokerClient)consumer.Client).Disconnecting.AddHandler(_ =>
        {
            isDisconnecting = true;
            return ValueTask.CompletedTask;
        });

        try
        {
            await consumer.TriggerReconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(100);
            isDisconnecting.ShouldBeFalse();
        }
        finally
        {
            releaseProcessing.SetResult();
        }

        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= 1 && isDisconnecting && consumer.Client.Status == ClientStatus.Initialized);
        isDisconnecting.ShouldBeTrue();
        consumer.Client.Status.ShouldBe(ClientStatus.Initialized);

        await publisher.PublishEventAsync(new TestEventOne());
        await AsyncTestingUtil.WaitAsync(() => committedOutputMessages >= 2);

        processedInputMessages.ShouldBe(2);
        committedOutputMessages.ShouldBe(2);
        Helper.GetConsumerGroup("input").GetCommittedOffsetsCount("input").ShouldBe(2);
    }

    // The messages would otherwise be processed again, after their output was committed
    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsToTransaction_WhenPartitionIsBeingRevoked()
    {
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestingCollection<string> batches = [];
        LogEventsCollector logEventsCollector = new();

        await RunTransactionalConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleBatchAsync),
            endpoint => endpoint.EnableBatchProcessing(2),
            logEventsCollector);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
            List<TestEventOne> messages = await batch.ToListAsync();
            await publisher.PublishAsync(new TestEventTwo());
            processing.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            transaction.Commit();
            batches.Add(string.Join("+", messages.Select(message => message.ContentEventOne)));
        }

        await ProduceInputAsync("0", "1");
        await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Helper.GetConsumerGroup("input").Rebalance();
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsChannelStopping);
        logEventsCollector.ContainsChannelStopping().ShouldBeTrue();
        release.SetResult();

        await AsyncTestingUtil.WaitAsync(() => logEventsCollector.Count(KafkaLogEvents.PartitionAssigned.EventId) == 2);
        await ProduceInputAsync("2", "3");
        await AsyncTestingUtil.WaitAsync(() => batches.Count == 2);

        batches.ShouldBe(["0+1", "2+3"]);
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@2").ShouldBeTrue();
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@4").ShouldBeTrue();
        logEventsCollector.Count(KafkaLogEvents.OffsetSentToTransaction.EventId).ShouldBe(2);
    }

    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsReceivedSoFar_WhenCommittingInMiddleOfCustomSequence()
    {
        TestingCollection<int> committedTransactions = [];
        LogEventsCollector logEventsCollector = new();

        await RunTransactionalConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<TestEventOneSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleSequenceAsync),
            _ =>
            {
            },
            logEventsCollector);

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, IPublisher publisher)
        {
            int count = 0;

            await foreach (TestEventOne dummy in messages)
            {
                // The message being processed isn't included yet
                if (++count == 2)
                    await CommitTransactionAsync();
            }

            await CommitTransactionAsync();

            async Task CommitTransactionAsync()
            {
                using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
                await publisher.PublishAsync(new TestEventTwo());
                transaction.Commit();
                committedTransactions.Add(logEventsCollector.Count(KafkaLogEvents.OffsetSentToTransaction.EventId));
            }
        }

        await ProduceInputAsync("0", "1", "2");
        await AsyncTestingUtil.WaitAsync(() => committedTransactions.Count == 2);

        committedTransactions.ShouldBe([1, 2]);
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@1").ShouldBeTrue();
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@3").ShouldBeTrue();
    }

    // The chunks belong to the transaction of the batch already, but the message wasn't added to the batch yet
    [Fact]
    public async Task KafkaTransactions_ShouldNotSendOffsets_WhenCommittingBeforeReadingBatchStartingWithChunkedMessage()
    {
        TestingCollection<int> batches = [];
        LogEventsCollector logEventsCollector = new();

        await RunTransactionalConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleBatchAsync),
            endpoint => endpoint.EnableBatchProcessing(2),
            logEventsCollector);

        async Task HandleBatchAsync(IAsyncEnumerable<TestEventOne> batch, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
            await publisher.PublishAsync(new TestEventTwo());
            transaction.Commit();
            batches.Add(logEventsCollector.Count(KafkaLogEvents.OffsetSentToTransaction.EventId));

            await batch.ToListAsync();
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new TestEventOne { ContentEventOne = "chunked message" });
        IProducer producer = Helper.GetProducerForEndpoint("input");
        await producer.RawProduceAsync(payload[..10], HeadersHelper.GetChunkHeaders("1", 0, 2, typeof(TestEventOne)));
        await producer.RawProduceAsync(payload[10..], HeadersHelper.GetChunkHeaders("1", 1, 2, typeof(TestEventOne)));
        await AsyncTestingUtil.WaitAsync(() => batches.Count == 1);

        batches.ShouldBe([0]);
    }

    // The sequence is given up before the message is processed, for its offset not to be held back by it
    [Fact]
    public async Task KafkaTransactions_ShouldSendOffset_WhenMessageBreaksIncompleteCustomSequence()
    {
        TestingCollection<int> committedTransactions = [];
        LogEventsCollector logEventsCollector = new();

        await RunTransactionalConsumerAsync(
            builder => builder
                .AddTransientSequenceReader<TestEventOneSequenceReader>()
                .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync)
                .AddDelegateSubscriber<TestEventTwo, IPublisher>(HandleMessageAsync),
            _ =>
            {
            },
            logEventsCollector);

        static async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages) => await messages.ToListAsync();

        async Task HandleMessageAsync(TestEventTwo message, IPublisher publisher)
        {
            using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
            await publisher.PublishAsync(new TestEventTwo());
            transaction.Commit();
            committedTransactions.Add(logEventsCollector.Count(KafkaLogEvents.OffsetSentToTransaction.EventId));
        }

        await ProduceInputAsync("0");
        await ProduceInputMessageAsync(new TestEventTwo { ContentEventTwo = "1" });
        await AsyncTestingUtil.WaitAsync(() => committedTransactions.Count == 1);

        committedTransactions.ShouldBe([1]);
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@2").ShouldBeTrue();
    }

    // The subscriber has the context of the first message only
    [Fact]
    public async Task KafkaTransactions_ShouldSendOffsetsOfAllPartitions_WhenStreaming()
    {
        TestingCollection<string?> processed = [];
        LogEventsCollector logEventsCollector = new();

        await RunTransactionalConsumerAsync(
            builder => builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, IPublisher>(HandleStreamAsync),
            endpoint => endpoint.AllowStreaming(),
            logEventsCollector,
            consumer => consumer.ProcessAllPartitionsTogether(),
            2);

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> messages, IPublisher publisher)
        {
            await foreach (TestEventOne message in messages)
            {
                using IKafkaTransaction transaction = publisher.InitKafkaTransaction();
                await publisher.PublishAsync(new TestEventTwo { ContentEventTwo = message.ContentEventOne });
                transaction.Commit();
                processed.Add(message.ContentEventOne);
            }
        }

        for (int i = 0; i < 3; i++)
        {
            foreach (int partition in new[] { 0, 1 })
            {
                await ProduceInputMessageAsync(new TestEventOne { ContentEventOne = $"{partition}-{i}" }, partition);
            }
        }

        await AsyncTestingUtil.WaitAsync(() => processed.Count == 6);

        // Each message is committed once the next one is pulled, and its offset is sent with it
        processed.Count.ShouldBe(6);
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@1").ShouldBeTrue();
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[0]@2").ShouldBeTrue();
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[1]@1").ShouldBeTrue();
        logEventsCollector.Contains(KafkaLogEvents.OffsetSentToTransaction.EventId, "input[1]@2").ShouldBeTrue();
    }

    private async Task RunTransactionalConsumerAsync(
        Action<SilverbackBuilder> configure,
        Action<KafkaConsumerEndpointConfigurationBuilder<object>> configureEndpoint,
        LogEventsCollector logEventsCollector,
        Action<KafkaConsumerConfigurationBuilder>? configureConsumer = null,
        int partitionsCount = 1) =>
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(partitionsCount)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddProducer(producer => producer
                        .EnableTransactions("transactional-id")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("output")))
                    .AddProducer(producer => producer
                        .Produce<TestEventOne>(endpoint => endpoint.ProduceTo("input")))
                    .AddConsumer(consumer =>
                    {
                        consumer
                            .WithGroupId("input")
                            .SendOffsetsToTransaction()
                            .Consume<object>(endpoint =>
                            {
                                endpoint.ConsumeFrom("input");
                                configureEndpoint.Invoke(endpoint);
                            });

                        configureConsumer?.Invoke(consumer);
                    }));

            configure.Invoke(builder);
        });

    private async Task ProduceInputAsync(params string[] contents)
    {
        IProducer producer = Helper.GetProducerForEndpoint("input");

        foreach (string content in contents)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = content });
        }
    }

    private async Task ProduceInputMessageAsync(object message, int partition = 0) =>
        await Helper.GetProducer(configuration => configuration
                .WithBootstrapServers("PLAINTEXT://e2e")
                .Produce<object>(endpoint => endpoint.ProduceTo("input", partition)))
            .ProduceAsync(message);
}
