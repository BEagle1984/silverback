// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class ErrorPoliciesTests
{
    [Fact]
    public async Task StopPolicy_ShouldStopConsumerAndDisconnect_WhenCommitFailsAfterConsumerIsCommitted()
    {
        TestingCollection<string> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();

        // The first commit fails after the consumer was committed, as when a Committed handler throws
        TransactionEventsTracker transactionEventsTracker = new(failingCommitsCount: 1, isFailingAfterConsumerCommit: true);

        // The default error policy (stop) applies
        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddSingletonBrokerBehavior(transactionEventsTracker));

        void HandleMessage(TestEventOne message) => receivedMessages.Add(message.ContentEventOne!);

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 3" });

        // The transaction can't be rolled back anymore: the consumer is just stopped and disconnected, as for a batch, instead of consuming
        // the next messages
        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        await AsyncTestingUtil.WaitAsync(
            () => consumer.Client.Status == ClientStatus.Disconnected && consumer.StatusInfo.Status == ConsumerStatus.Stopped,
            TimeSpan.FromSeconds(10));

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(["Message 1"]);
        transactionEventsTracker.Events.ShouldBe(["Committing", "Committed"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);

        // The commit exception is logged once and rethrown, which logs it as fatal, instead of the failure of the rollback
        logEventsCollector.Count(IntegrationLogEvents.ProcessingConsumedMessageError.EventId).ShouldBe(1);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeTrue();
        logEventsCollector.ContainsProcessingFatalError(exception =>
                exception?.GetBaseException() is not InvalidOperationException { Message: "Commit failed." })
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("skip")]
    [InlineData("move")]
    public async Task ErrorPolicy_ShouldNotBeApplied_WhenCommitFailsAfterConsumerIsCommitted(string policy)
    {
        TestingCollection<string> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();
        IStopConsumerErrorPolicyCallback callback = (IStopConsumerErrorPolicyCallback)Substitute.For(
            [
                typeof(IStopConsumerErrorPolicyCallback),
                typeof(IRetryErrorPolicyCallback),
                typeof(ISkipMessageErrorPolicyCallback),
                typeof(IMoveMessageErrorPolicyCallback)
            ],
            []);

        // The first commit fails after the consumer was committed, as when a Committed handler throws
        TransactionEventsTracker transactionEventsTracker = new(failingCommitsCount: 1, isFailingAfterConsumerCommit: true);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce(endpoint => endpoint.ProduceTo(MoveTargetTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(errorPolicy => ConfigureErrorPolicy(errorPolicy, policy)))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddSingletonBrokerBehavior(transactionEventsTracker)
            .AddSingletonErrorPolicyCallback(callback));

        void HandleMessage(TestEventOne message) => receivedMessages.Add(message.ContentEventOne!);

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 3" });

        // The transaction can't be rolled back anymore: the policy isn't applied, since retrying, skipping or moving the message requires
        // rolling it back, and the consumer is stopped and disconnected, as with the stop policy
        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        await AsyncTestingUtil.WaitAsync(
            () => consumer.Client.Status == ClientStatus.Disconnected && consumer.StatusInfo.Status == ConsumerStatus.Stopped,
            TimeSpan.FromSeconds(10));

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(["Message 1"]);
        transactionEventsTracker.Events.ShouldBe(["Committing", "Committed"]);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(1);
        Helper.GetTopic(MoveTargetTopicName).MessagesCount.ShouldBe(0);

        // Only the stop callbacks are invoked
        await callback.Received(1).OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());
        callback.ReceivedCalls().Count().ShouldBe(1);

        // The commit exception is logged once and rethrown, which logs it as fatal, instead of the failure of the rollback
        logEventsCollector.Count(IntegrationLogEvents.ProcessingConsumedMessageError.EventId).ShouldBe(1);
        logEventsCollector.Count(IntegrationLogEvents.RollbackToRetryFailed.EventId).ShouldBe(0);
        logEventsCollector.Count(IntegrationLogEvents.RollbackToSkipFailed.EventId).ShouldBe(0);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeTrue();
        logEventsCollector.ContainsProcessingFatalError(exception =>
                exception?.GetBaseException() is not InvalidOperationException { Message: "Commit failed." })
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("message", true)]
    [InlineData("message", false)]
    [InlineData("batch", true)]
    [InlineData("batch", false)]
    [InlineData("batch-left-early", true)]
    [InlineData("batch-left-early", false)]
    [InlineData("batch-with-partially-read-message", true)]
    [InlineData("batch-with-partially-read-message", false)]
    public async Task StopPolicy_ShouldStopConsumerAndDisconnect_WhenCommitFailsAfterConsumerIsCommittedWhilePartitionIsBeingRevoked(
        string processing,
        bool isCanceled)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        int processingCount = 0;
        LogEventsCollector logEventsCollector = new();
        bool isRevocationDetected = false;
        TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();

        // E.g. a timed out HTTP request, unrelated to the revocation
        Exception commitException = isCanceled ? new TaskCanceledException("Commit failed.") : new InvalidOperationException("Commit failed.");

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverbackBuilder = services
                .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(2)))
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId(DefaultGroupId)
                        .CommitOffsetEach(1)
                        .Consume<BinaryMessage>(ConfigureEndpoint)))
                .AddSingletonErrorPolicyCallback(callback)
                .AddSingletonBrokerBehavior<TimeoutConsumerBehavior>();

            if (processing == "message")
                silverbackBuilder.AddDelegateSubscriber<BinaryMessage, ISilverbackContext>(HandleMessage);
            else
                silverbackBuilder.AddDelegateSubscriber<IAsyncEnumerable<BinaryMessage>, ISilverbackContext>(HandleBatchAsync);
        });

        void ConfigureEndpoint(KafkaConsumerEndpointConfigurationBuilder<BinaryMessage> endpoint)
        {
            endpoint
                .ConsumeFrom(DefaultTopicName)
                .OnError(policy => policy
                    .Retry(retry => retry.ApplyTo<TimeoutException>().WithInterval(TimeSpan.FromMinutes(1)))
                    .ThenStop());

            if (processing != "message")
                endpoint.EnableBatchProcessing(processing == "batch-left-early" ? 10 : 2);
        }

        void HandleMessage(BinaryMessage message, ISilverbackContext context) => FailCommit(context);

        async Task HandleBatchAsync(IAsyncEnumerable<BinaryMessage> batch, ISilverbackContext context)
        {
            FailCommit(context);

            int messagesCount = 0;

            await foreach (BinaryMessage message in batch)
            {
                if (processing == "batch-left-early")
                    break;

                // Read the only chunk received, for the chunk not to be still being pushed when the batch completes
                if (++messagesCount == 2 && processing == "batch-with-partially-read-message")
                    await message.Content!.ReadExactlyAsync(new byte[1]);
            }
        }

        void FailCommit(ISilverbackContext context)
        {
            Interlocked.Increment(ref processingCount);

            // Not asynchronous, since the exceptions of the asynchronous handlers are wrapped in an AggregateException
            context.GetConsumerPipelineContext().TransactionManager.Committed.AddHandler(_ =>
            {
                committed.TrySetResult();

                // The revocation interrupts the retry delay in the other partition once the reading of both partitions was canceled
                isRevocationDetected = SpinWait.SpinUntil(logEventsCollector.ContainsRetryProcessing, timeout);

                throw commitException;
            });
        }

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);
        await GetPartitionProducer(1).RawProduceAsync("Retry"u8.ToArray(), [new MessageHeader(TimeoutConsumerBehavior.HeaderName, "true")]);
        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting, timeout);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        IProducer producer = GetPartitionProducer(0);
        await producer.RawProduceAsync("Message 1"u8.ToArray(), HeadersHelper.GetHeaders("0"));

        if (processing == "batch")
            await producer.RawProduceAsync("Message 2"u8.ToArray(), HeadersHelper.GetHeaders("1"));
        else if (processing == "batch-with-partially-read-message")
            await producer.RawProduceAsync("Mess"u8.ToArray(), HeadersHelper.GetChunkHeaders("1", 0, 3));

        await committed.Task.WaitAsync(timeout);
        long committedOffsetsCount = DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName);

        await Task.Run(DefaultConsumerGroup.Rebalance).WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(
            () => consumer.Client.Status == ClientStatus.Disconnected && consumer.StatusInfo.Status == ConsumerStatus.Stopped,
            timeout);

        isRevocationDetected.ShouldBeTrue();

        // As without the revocation: the committed messages can't be rolled back anymore, and aren't processed again
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        processingCount.ShouldBe(1);
        committedOffsetsCount.ShouldBeGreaterThan(0);
        DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(committedOffsetsCount);
        await callback.Received(1).OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>());

        // The commit exception is logged once and rethrown, which logs it as fatal, instead of the failure of the rollback
        EventId errorEventId = processing == "message"
            ? IntegrationLogEvents.ProcessingConsumedMessageError.EventId
            : IntegrationLogEvents.SequenceProcessingError.EventId;
        logEventsCollector.Count(errorEventId, exception => exception is not TimeoutException).ShouldBe(1);
        logEventsCollector.ContainsProcessingFatalError().ShouldBeTrue();
        logEventsCollector.ContainsProcessingFatalError(exception => exception?.GetBaseException() != commitException).ShouldBeFalse();
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("retry")]
    [InlineData("skip")]
    [InlineData("move")]
    public async Task ErrorPolicy_ShouldBeApplied_WhenCommitFailsBeforeConsumerIsCommitted(string policy)
    {
        TestingCollection<string> receivedMessages = [];
        LogEventsCollector logEventsCollector = new();

        // The first commit fails before the consumer is committed, as when a Committing handler throws (e.g., the client-side offset store
        // fails)
        TransactionEventsTracker transactionEventsTracker = new(failingCommitsCount: 1);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector))
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options
                .AddMockedKafka(mockOptions => mockOptions.WithDefaultPartitionsCount(1)))
            .AddKafkaClients(clients => clients
                .WithBootstrapServers("PLAINTEXT://e2e")
                .AddProducer(producer => producer
                    .Produce(endpoint => endpoint.ProduceTo(MoveTargetTopicName)))
                .AddConsumer(consumer => consumer
                    .WithGroupId(DefaultGroupId)
                    .CommitOffsetEach(1)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(errorPolicy => ConfigureErrorPolicy(errorPolicy, policy)))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage)
            .AddSingletonBrokerBehavior(transactionEventsTracker));

        void HandleMessage(TestEventOne message) => receivedMessages.Add(message.ContentEventOne!);

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 1" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 2" });
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Message 3" });

        IConsumer consumer = Helper.GetConsumerForEndpoint(DefaultTopicName);

        if (policy == "stop")
        {
            // The transaction is rolled back and the consumer is stopped and disconnected
            await AsyncTestingUtil.WaitAsync(
                () => consumer.Client.Status == ClientStatus.Disconnected && transactionEventsTracker.Events.Contains("Aborted"),
                TimeSpan.FromSeconds(10));

            consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
            receivedMessages.ShouldBe(["Message 1"]);
            transactionEventsTracker.Events.ShouldBe(["Committing", "Aborting", "Aborted"]);
            DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(0);
        }
        else
        {
            // The message is retried (consuming it again), skipped or moved
            await Helper.WaitUntilAllMessagesAreConsumedAsync();

            consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
            receivedMessages.ShouldBe(
                policy == "retry"
                    ? ["Message 1", "Message 1", "Message 2", "Message 3"]
                    : ["Message 1", "Message 2", "Message 3"]);
            transactionEventsTracker.Events.Take(3).ShouldBe(["Committing", "Aborting", "Aborted"]);
            transactionEventsTracker.Events.Count(transactionEvent => transactionEvent == "Aborted").ShouldBe(1);
            DefaultConsumerGroup.GetCommittedOffsetsCount(DefaultTopicName).ShouldBe(3);
            logEventsCollector.ContainsProcessingFatalError().ShouldBeFalse();
        }

        Helper.GetTopic(MoveTargetTopicName).MessagesCount.ShouldBe(policy == "move" ? 1 : 0);
        logEventsCollector.Count(IntegrationLogEvents.ProcessingConsumedMessageError.EventId).ShouldBe(1);
    }

    private IProducer GetPartitionProducer(int partition) => Helper.GetProducer(producer => producer
        .WithBootstrapServers("PLAINTEXT://e2e")
        .Produce<BinaryMessage>(endpoint => endpoint.ProduceTo(DefaultTopicName, partition)));

    // Fails the marked messages before they are added to a sequence
    private sealed class TimeoutConsumerBehavior : IConsumerBehavior
    {
        public const string HeaderName = "x-test-timeout";

        public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.RawSequencer - 1;

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken) =>
            context.Envelope.Headers.Contains(HeaderName)
                ? throw new TimeoutException("Retry!")
                : next(context, cancellationToken);
    }
}
