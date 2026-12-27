// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Testing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

[Trait("Type", "E2E")]
[Trait("Broker", "Kafka")]
public class LifecycleCallsTests : LifecycleCallsTestsBase
{
    private const string DefaultTopicName = "default-e2e-topic";

    public LifecycleCallsTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    private IKafkaTestingHelper Helper => field ??= Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    public async Task LifecycleCall_ShouldReturn_WhenAwaitedByAbortedHandlerInvokedByStop(LifecycleCall call)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LifecycleCaller? caller = null;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId("e2e-consumer-group-1")
                    .AutoResetOffsetToEarliest()
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume<BinaryMessage>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(10, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>, ISilverbackContext, CancellationToken>(HandleBatchAsync));

        async Task HandleBatchAsync(IAsyncEnumerable<BinaryMessage> batch, ISilverbackContext context, CancellationToken cancellationToken)
        {
            context.GetConsumerPipelineContext().TransactionManager.Aborted.AddHandler(
                _ => new ValueTask(caller.ShouldNotBeNull().CallOnceAsync()));

            await foreach (BinaryMessage dummy in batch.WithCancellation(cancellationToken))
            {
                // The batch isn't complete, so the stop has to abort it
                processingStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        caller = new LifecycleCaller(call, consumer);
        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<byte[]>(endpoint => endpoint.ProduceTo(DefaultTopicName)));
        await producer.RawProduceAsync([0x01], HeadersHelper.GetChunkHeaders("1", 0, 1, typeof(BinaryMessage)));
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await caller.WaitUntilCarriedOutAfterStopAsync();
    }

    protected override void AddBroker(
        SilverbackBuilder builder,
        int channelsCount,
        SubscriberType subscriberType,
        Action<IErrorPolicyBuilder> configureErrorPolicy) =>
        builder
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(channelsCount)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId("e2e-consumer-group-1")
                    .AutoResetOffsetToEarliest()
                    .DisableAutoCommit()
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint =>
                        ConfigureEndpoint(endpoint.ConsumeFrom(DefaultTopicName), subscriberType, configureErrorPolicy))));

    protected override async Task ProduceAsync(string content, int channel = 0)
    {
        IProducer producer = Helper.GetProducer(producer => producer
            .WithBootstrapServers("PLAINTEXT://e2e")
            .Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName, channel)));

        await producer.ProduceAsync(new TestEventOne { ContentEventOne = content });
    }
}
