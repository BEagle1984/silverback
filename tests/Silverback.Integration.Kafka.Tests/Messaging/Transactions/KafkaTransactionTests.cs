// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Serialization;
using Silverback.Messaging.Transactions;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Transactions;

public class KafkaTransactionTests
{
    [Fact]
    public void Commit_ShouldCommitTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.Commit();

        confluentProducer.Received(1).CommitTransaction();
    }

    [Fact]
    public void Commit_ShouldSendConsumedMessageOffsetsToTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        IConfluentConsumerWrapper confluentConsumerWrapper = Substitute.For<IConfluentConsumerWrapper>();
        confluentConsumerWrapper.Initializing.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Initialized.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        KafkaConsumer consumer = new(
            "consumer1",
            confluentConsumerWrapper,
            new KafkaConsumerConfiguration
            {
                SendOffsetsToTransaction = true
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        context.SetConsumerPipelineContext(
            ConsumerPipelineContextHelper.CreateSubstitute(
                identifier: new KafkaOffset("test", 1, 42),
                consumer: consumer));

        transaction.Commit();

        confluentProducer.Received(1).SendOffsetsToTransaction(
            Arg.Is<IReadOnlyList<TopicPartitionOffset>>(offsets =>
                offsets.Count == 1 &&
                offsets[0].Topic == "test" &&
                offsets[0].Partition.Value == 1 &&
                offsets[0].Offset.Value == 43),
            Arg.Any<IConsumerGroupMetadata>());
    }

    [Fact]
    public void Commit_ShouldSendSequenceOffsetsToTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        IConfluentConsumerWrapper confluentConsumerWrapper = Substitute.For<IConfluentConsumerWrapper>();
        confluentConsumerWrapper.Initializing.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Initialized.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        KafkaConsumer consumer = new(
            "consumer1",
            confluentConsumerWrapper,
            new KafkaConsumerConfiguration
            {
                SendOffsetsToTransaction = true
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetCommitIdentifiers().Returns(
        [
            new KafkaOffset("test", 2, 4),
            new KafkaOffset("test", 4, 2)
        ]);
        context.SetConsumerPipelineContext(
            ConsumerPipelineContextHelper.CreateSubstitute(
                identifier: new KafkaOffset("test", 1, 42),
                sequence: sequence,
                consumer: consumer));

        transaction.Commit();

        confluentProducer.Received(1).SendOffsetsToTransaction(
            Arg.Is<IReadOnlyCollection<TopicPartitionOffset>>(offsets =>
                offsets.Count == 2 &&
                offsets.ElementAt(0).Topic == "test" &&
                offsets.ElementAt(0).Partition.Value == 2 &&
                offsets.ElementAt(0).Offset == 5 &&
                offsets.ElementAt(1).Topic == "test" &&
                offsets.ElementAt(1).Partition.Value == 4 &&
                offsets.ElementAt(1).Offset == 3),
            Arg.Any<IConsumerGroupMetadata>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("Major Code Smell", "S2925:\"Thread.Sleep\" should not be used in tests", Justification = "The poll is synchronous")]
    public async Task Commit_ShouldThrowAndLeaveTransactionPending_WhenPartitionWasLostWhileProcessing()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TopicPartition topicPartition = new("test", 1);
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        IConfluentConsumerWrapper confluentConsumerWrapper = Substitute.For<IConfluentConsumerWrapper>();
        confluentConsumerWrapper.Status.Returns(ClientStatus.Initialized);
        confluentConsumerWrapper.Initializing.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Initialized.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        TaskCompletionSource<KafkaOffset> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IConsumerBehavior behavior = Substitute.For<IConsumerBehavior>();
        behavior.HandleAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<ConsumerBehaviorHandler>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                processingStarted.TrySetResult((KafkaOffset)call.Arg<ConsumerPipelineContext>().Envelope.BrokerMessageIdentifier);

                return new ValueTask(processingCompleted.Task.WaitAsync(timeout));
            });
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviorsProvider.GetBehaviorsList().Returns([behavior]);
        KafkaConsumer consumer = new(
            "consumer1",
            confluentConsumerWrapper,
            new KafkaConsumerConfiguration
            {
                SendOffsetsToTransaction = true,
                Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                [
                    new KafkaConsumerEndpointConfiguration
                    {
                        Deserializer = new JsonMessageDeserializer<string>(),
                        TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset(topicPartition, Offset.Unset)])
                    }
                ])
            },
            behaviorsProvider,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        int pollsCount = 0;
        confluentConsumerWrapper.Consume(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref pollsCount) == 1)
            {
                consumer.OnPartitionsAssigned([new TopicPartitionOffset(topicPartition, 42)]);

                return new ConsumeResult<byte[]?, byte[]?>
                {
                    TopicPartitionOffset = new TopicPartitionOffset(topicPartition, 42),
                    Message = new Message<byte[]?, byte[]?> { Headers = [] }
                };
            }

            // Bounds the polls
            Thread.Sleep(10);

            return null;
        });
        await consumer.StartAsync();
        KafkaOffset offset = await processingStarted.Task.WaitAsync(timeout);
        context.SetConsumerPipelineContext(ConsumerPipelineContextHelper.CreateSubstitute(identifier: offset, consumer: consumer));

        consumer.OnPartitionsLost([new TopicPartitionOffset(topicPartition, 43)]);
        Action act = transaction.Commit;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldContain("was lost");
        confluentProducer.DidNotReceiveWithAnyArgs().SendOffsetsToTransaction(
            Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>(),
            Arg.Any<IConsumerGroupMetadata>());
        confluentProducer.DidNotReceive().CommitTransaction();

        transaction.Dispose();

        confluentProducer.Received(1).AbortTransaction();

        processingCompleted.SetResult();
        await consumer.StopAsync().AsTask().WaitAsync(timeout);
    }

    [Fact]
    public void Commit_ShouldNotSendOffsets_WhenSendOffSetToTransactionIsFalse()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        IConfluentConsumerWrapper confluentConsumerWrapper = Substitute.For<IConfluentConsumerWrapper>();
        confluentConsumerWrapper.Initializing.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Initialized.Returns(new AsyncEvent<BrokerClient>());
        confluentConsumerWrapper.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        KafkaConsumer consumer = new(
            "consumer1",
            confluentConsumerWrapper,
            new KafkaConsumerConfiguration
            {
                SendOffsetsToTransaction = false
            },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        context.SetConsumerPipelineContext(
            ConsumerPipelineContextHelper.CreateSubstitute(
                identifier: new KafkaOffset("test", 1, 42),
                consumer: consumer));

        transaction.Commit();

        confluentProducer.DidNotReceive().SendOffsetsToTransaction(
            Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>(),
            Arg.Any<IConsumerGroupMetadata>());
    }

    [Fact]
    public void Abort_ShouldAbortTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.Abort();

        confluentProducer.Received(1).AbortTransaction();
    }

    [Fact]
    public void Dispose_ShouldAbortTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.Dispose();

        confluentProducer.Received(1).AbortTransaction();
    }

    [Fact]
    public void Dispose_ShouldNotAbortTransaction_WhenNotPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        transaction.Dispose();

        confluentProducer.DidNotReceive().AbortTransaction();
    }

    [Fact]
    public void Begin_ShouldBeginTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        transaction.Begin();

        confluentProducer.Received(1).BeginTransaction();
    }

    [Fact]
    public void EnsureBegin_ShouldBeginTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        transaction.EnsureBegin();

        confluentProducer.Received(1).BeginTransaction();
    }

    [Fact]
    public void EnsureBegin_ShouldNotBeginTransaction_WhenAlreadyPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.EnsureBegin();

        confluentProducer.Received(1).BeginTransaction();
    }

    [Fact]
    public void EnsureBegin_ShouldThrow_WhenNotBoundToProducer()
    {
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);

        Action act = transaction.EnsureBegin;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not bound to a producer.");
    }

    [Fact]
    public void Begin_ShouldThrow_WhenNotBoundToProducer()
    {
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);

        Action act = transaction.Begin;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not bound to a producer.");
    }

    [Fact]
    public void Commit_ShouldThrow_WhenNotBoundToProducer()
    {
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);

        Action act = transaction.Commit;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not bound to a producer.");
    }

    [Fact]
    public void Commit_ShouldThrow_WhenNotPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        Action act = transaction.Commit;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not pending.");
        confluentProducer.DidNotReceive().CommitTransaction();
    }

    [Fact]
    public void Commit_ShouldNotSendOffsets_WhenNotInConsumerPipelineContext()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.Commit();

        confluentProducer.DidNotReceive().SendOffsetsToTransaction(
            Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>(),
            Arg.Any<IConsumerGroupMetadata>());
        confluentProducer.Received(1).CommitTransaction();
    }

    [Fact]
    public void Commit_ShouldNotSendOffsets_WhenConsumerIsNotKafkaConsumer()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();
        context.SetConsumerPipelineContext(
            ConsumerPipelineContextHelper.CreateSubstitute(
                identifier: new KafkaOffset("test", 1, 42),
                consumer: Substitute.For<IConsumer>()));

        transaction.Commit();

        confluentProducer.DidNotReceive().SendOffsetsToTransaction(
            Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>(),
            Arg.Any<IConsumerGroupMetadata>());
        confluentProducer.Received(1).CommitTransaction();
    }

    [Fact]
    public void Commit_ShouldUnbindProducerAndCompleteTransaction()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        IConfluentProducerWrapper otherConfluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.Commit();

        Action abort = transaction.Abort;
        abort.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not pending.");
        Action ensureBegin = transaction.EnsureBegin;
        ensureBegin.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not bound to a producer.");

        transaction.BindConfluentProducer(otherConfluentProducer);
        transaction.EnsureBegin();

        otherConfluentProducer.Received(1).BeginTransaction();
    }

    [Fact]
    public void Abort_ShouldThrow_WhenNotPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        Action act = transaction.Abort;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is not pending.");
        confluentProducer.DidNotReceive().AbortTransaction();
    }

    [Fact]
    public void Abort_ShouldAbortTransaction_WhenCommitFailed()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        confluentProducer.When(producer => producer.CommitTransaction()).Throw(new InvalidOperationException("test"));
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();
        Action commit = transaction.Commit;
        commit.ShouldThrow<InvalidOperationException>();

        transaction.Abort();

        confluentProducer.Received(1).AbortTransaction();
    }

    [Fact]
    public void AbortIfPending_ShouldAbortTransaction_WhenPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);
        transaction.Begin();

        transaction.AbortIfPending();

        confluentProducer.Received(1).AbortTransaction();
    }

    [Fact]
    public void AbortIfPending_ShouldNotAbortTransaction_WhenNotPending()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        transaction.AbortIfPending();

        confluentProducer.DidNotReceive().AbortTransaction();
    }

    [Fact]
    public void Dispose_ShouldRemoveTransactionFromContext()
    {
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);

        transaction.Dispose();

        Action act = () => context.GetKafkaTransaction();
        act.ShouldThrow<InvalidOperationException>();
    }

    [Fact]
    public void BindConfluentProducer_ShouldNotThrow_WhenBindingSameProducerAgain()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        transaction.BindConfluentProducer(confluentProducer);

        transaction.Begin();
        confluentProducer.Received(1).BeginTransaction();
    }

    [Fact]
    public void BindConfluentProducer_ShouldThrow_WhenAlreadyBoundToAnotherProducer()
    {
        IConfluentProducerWrapper confluentProducer = Substitute.For<IConfluentProducerWrapper>();
        IConfluentProducerWrapper otherConfluentProducer = Substitute.For<IConfluentProducerWrapper>();
        SilverbackContext context = new(Substitute.For<IServiceProvider>());
        KafkaTransaction transaction = new(context);
        transaction.BindConfluentProducer(confluentProducer);

        Action act = () => transaction.BindConfluentProducer(otherConfluentProducer);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction is already bound to a producer.");
    }
}
