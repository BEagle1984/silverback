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
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public class IncompleteSequenceTests : KafkaTests
{
    public IncompleteSequenceTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task IncompleteSequence_ShouldBeCommittedWithNextMessage_WhenStoppingWhileNextMessageIsProcessed()
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddTransientSequenceReader<TestEventOneSequenceReader>()
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleSequenceAsync)
            .AddDelegateSubscriber<TestEventTwo, CancellationToken>(HandleMessageAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages)
        {
            await foreach (TestEventOne message in messages)
            {
                received.Add(message.ContentEventOne);
            }
        }

        async Task HandleMessageAsync(TestEventTwo message, CancellationToken cancellationToken)
        {
            processing.TrySetResult();
            await cancellationToken.AsTask();
            received.Add(message.ContentEventTwo);
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = "one" });
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = "two" });
        await publisher.PublishAsync(new TestEventTwo { ContentEventTwo = "next" });
        await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await StopConsumerAsync();

        received.ShouldBe(["one", "two", "next"]);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 3);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task IncompleteSequence_ShouldBeCommittedWithNextMessage_WhenSkippedByErrorPolicyBecauseOfStop()
    {
        TestingCollection<string?> received = [];
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SignalAbortBehavior behavior = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<IIntegrationEvent>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Skip()))))
            .AddTransientSequenceReader<TestEventOneSequenceReader>()
            .AddSingletonBrokerBehavior(behavior)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, CancellationToken>(HandleSequenceAsync)
            .AddDelegateSubscriber<TestEventTwo>(HandleMessageAsync));

        async Task HandleSequenceAsync(IAsyncEnumerable<TestEventOne> messages, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (TestEventOne message in messages.WithCancellation(cancellationToken))
                {
                    received.Add(message.ContentEventOne);
                }
            }
            catch (OperationCanceledException exception)
            {
                throw new InvalidOperationException("Not recognized as caused by the stop", exception);
            }
        }

        // Completes only after the sequence was skipped
        async Task HandleMessageAsync(TestEventTwo message)
        {
            processing.TrySetResult();
            await behavior.Aborted.WaitAsync(TimeSpan.FromSeconds(10));
            received.Add(message.ContentEventTwo);
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = "one" });
        await publisher.PublishAsync(new TestEventOne { ContentEventOne = "two" });
        await publisher.PublishAsync(new TestEventTwo { ContentEventTwo = "next" });
        await processing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await StopConsumerAsync();

        received.ShouldBe(["one", "two", "next"]);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 3);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
    }

    [Fact]
    public async Task IncompleteChunkedMessage_ShouldBeCommittedWithNextMessage_WhenStoppingWhileNextMessageIsInPipeline()
    {
        TestingCollection<string?> received = [];
        WaitForStopBehavior behavior = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer.Produce<TestEventOne>(endpoint => endpoint.ProduceTo(DefaultTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom(DefaultTopicName))))
            .AddSingletonBrokerBehavior(behavior)
            .AddDelegateSubscriber<TestEventOne>(message => received.Add(message.ContentEventOne)));

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.RawProduceAsync("{\"Con"u8.ToArray(), HeadersHelper.GetChunkHeaders("incomplete", 0, 3, typeof(TestEventOne)));
        await producer.RawProduceAsync("{\"ContentEventOne\":\"next\"}"u8.ToArray(), HeadersHelper.GetHeaders("next", typeof(TestEventOne)));
        await behavior.Processing.WaitAsync(TimeSpan.FromSeconds(10));

        await StopConsumerAsync();

        received.ShouldBe(["next"]);
        await AsyncTestingUtil.WaitAsync(() => DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName) == 2);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(2);
    }

    private Task StopConsumerAsync() =>
        Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single().StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    private sealed class TestEventOneSequenceReader : SequenceReaderBase
    {
        public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) =>
            ValueTask.FromResult(context.Envelope is IInboundEnvelope<TestEventOne>);

        protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult("triplet");

        protected override async ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
            await context.SequenceStore.GetAsync<TripletSequence>(sequenceId, true) is not { IsPending: true };

        protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
            new TripletSequence(sequenceId, context);
    }

    private sealed class SignalAbortBehavior : IConsumerBehavior
    {
        private readonly TaskCompletionSource _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Aborted => _aborted.Task;

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.TransactionHandler + 1;

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            context.TransactionManager.Aborted.AddHandler(_ =>
            {
                _aborted.TrySetResult();
                return ValueTask.CompletedTask;
            });

            return next(context, cancellationToken);
        }
    }

    // Holds the message that isn't a chunk until the consumer is stopping
    private sealed class WaitForStopBehavior : IConsumerBehavior
    {
        private readonly TaskCompletionSource _processing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Processing => _processing.Task;

        public int SortIndex => 300;

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            if (!context.Envelope.Headers.Contains(DefaultMessageHeaders.ChunkIndex))
            {
                _processing.TrySetResult();
                await cancellationToken.AsTask();
            }

            await next(context, cancellationToken);
        }
    }
}
