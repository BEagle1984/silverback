// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class TimeProviderTests : KafkaTests
{
    public TimeProviderTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task TimeProvider_ShouldNotPreventConsumingAndCommitting_WhenClockIsFrozen()
    {
        FakeTimeProvider timeProvider = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedKafka())
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddIntegrationSpyAndSubscriber());

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(new TestEventOne());
        await publisher.PublishEventAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        await Helper.WaitUntilAllMessagesAreCommittedAsync();

        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
        DefaultTopic.GetAllMessages().ShouldAllBe(message => message.Timestamp.UtcDateTime == timeProvider.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task TimeProvider_ShouldControlBatchMaxWaitTime()
    {
        FakeTimeProvider timeProvider = new();
        int receivedMessages = 0;
        TaskCompletionSource<int> batchCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .EnableBatchProcessing(10, TimeSpan.FromHours(1)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleBatch));

        async Task HandleBatch(IAsyncEnumerable<TestEventOne> batch)
        {
            await foreach (TestEventOne dummy in batch)
            {
                receivedMessages++;
            }

            batchCompleted.TrySetResult(receivedMessages);
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());
        await AsyncTestingUtil.WaitAsync(() => receivedMessages == 2);

        batchCompleted.Task.IsCompleted.ShouldBeFalse();

        timeProvider.Advance(TimeSpan.FromHours(1));

        (await batchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(2);
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
    }

    [Fact]
    public async Task TimeProvider_ShouldControlRetryDelay()
    {
        ObservableFakeTimeProvider timeProvider = new();
        TestingCollection<TestEventOne> receivedMessages = [];
        await ConfigureRetryAsync(timeProvider, receivedMessages);

        await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne());

        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromHours(1));
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TimeProvider_ShouldControlRetryDelay_WhenBehaviorCancelsItsOwnToken()
    {
        ObservableFakeTimeProvider timeProvider = new();
        TestingCollection<TestEventOne> receivedMessages = [];
        using CancelingConsumerBehavior behavior = new();
        await ConfigureRetryAsync(timeProvider, receivedMessages, behavior.Cancel, behavior);

        await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne());

        // The retry is still delayed, since the consumer wasn't stopped
        await AsyncTestingUtil.WaitAsync(() => timeProvider.StartedTimers.Contains(TimeSpan.FromHours(1)));
        timeProvider.StartedTimers.ShouldContain(TimeSpan.FromHours(1));
        await Task.Delay(100);
        receivedMessages.Count.ShouldBe(1);

        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromHours(1));
        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 2);
        receivedMessages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TimeProvider_ShouldNotPreventDisconnecting_WhenRetryDelayIsPending()
    {
        ObservableFakeTimeProvider timeProvider = new();
        TestingCollection<TestEventOne> receivedMessages = [];
        await ConfigureRetryAsync(timeProvider, receivedMessages);

        await Helper.GetProducerForEndpoint(DefaultTopicName).ProduceAsync(new TestEventOne());
        await AsyncTestingUtil.WaitAsync(() => timeProvider.StartedTimers.Contains(TimeSpan.FromHours(1)));
        timeProvider.StartedTimers.ShouldContain(TimeSpan.FromHours(1));

        IBrokerClient client = Helper.GetConsumerForEndpoint(DefaultTopicName).Client;
        await client.DisconnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        receivedMessages.Count.ShouldBe(1);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);

        // The message is consumed again after connecting
        await client.ConnectAsync();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TimeProvider_ShouldControlOutboxWorkerInterval()
    {
        ObservableFakeTimeProvider timeProvider = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka()
                .AddInMemoryOutbox()
                .AddOutboxWorker(worker => worker
                    .ProcessOutbox(outbox => outbox.UseMemory())
                    .WithInterval(TimeSpan.FromHours(1))))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce<IIntegrationEvent>(
                        "my-endpoint",
                        endpoint => endpoint
                            .ProduceTo(DefaultTopicName)
                            .StoreToOutbox(outbox => outbox.UseMemory())))));

        // The first round finds the outbox empty
        await AsyncTestingUtil.WaitAsync(() => timeProvider.StartedTimers.Contains(TimeSpan.FromHours(1)));
        await Host.ServiceProvider.GetRequiredService<IPublisher>().PublishEventAsync(new TestEventOne());
        (await Helper.Outbox.GetLengthAsync()).ShouldBe(1);

        await timeProvider.ElapseNextTimerAsync(TimeSpan.FromHours(1));
        await Helper.WaitUntilOutboxIsEmptyAsync();

        DefaultTopic.MessagesCount.ShouldBe(1);
    }

    private async Task ConfigureRetryAsync(
        TimeProvider timeProvider,
        TestingCollection<TestEventOne> receivedMessages,
        Action? beforeFailing = null,
        IConsumerBehavior? behavior = null)
    {
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services
                .AddSingleton(timeProvider)
                .AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .Consume<TestEventOne>(endpoint => endpoint
                            .ConsumeFrom(DefaultTopicName)
                            .OnError(policy => policy.Retry(retry => retry.WithInterval(TimeSpan.FromHours(1)))))))
                .AddDelegateSubscriber<TestEventOne>(HandleMessage);

            if (behavior != null)
                builder.AddSingletonBrokerBehavior(behavior);
        });

        void HandleMessage(TestEventOne message)
        {
            receivedMessages.Add(message);

            if (receivedMessages.Count > 1)
                return;

            beforeFailing?.Invoke();
            throw new InvalidOperationException("Retry!");
        }
    }

    // Passes its own token along the pipeline, like a behavior applying a timeout to the processing
    private sealed class CancelingConsumerBehavior : IConsumerBehavior, IDisposable
    {
        private readonly CancellationTokenSource _cancellationTokenSource = new();

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.TransactionHandler - 1;

        public void Cancel() => _cancellationTokenSource.Cancel();

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken) =>
            next(context, _cancellationTokenSource.Token);

        public void Dispose() => _cancellationTokenSource.Dispose();
    }
}
