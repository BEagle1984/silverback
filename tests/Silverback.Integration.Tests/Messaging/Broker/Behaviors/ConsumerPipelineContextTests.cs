// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Batch;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker.Behaviors;

public class ConsumerPipelineContextTests
{
    [Fact]
    public void Clone_ShouldReturnNewContext()
    {
        ConsumerPipelineContext context = CreateContext();

        ConsumerPipelineContext clonedContext = context.Clone();

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(context.Envelope);
        clonedContext.Consumer.ShouldBeSameAs(context.Consumer);
        clonedContext.SequenceStore.ShouldBeSameAs(context.SequenceStore);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
        clonedContext.Incarnation.ShouldBeSameAs(context.Incarnation);
    }

    [Fact]
    public void Clone_ShouldReturnNewContextWithProvidedEnvelope()
    {
        IInboundEnvelope? newEnvelope = Substitute.For<IInboundEnvelope>();
        ConsumerPipelineContext context = CreateContext();

        ConsumerPipelineContext clonedContext = context.Clone(newEnvelope);

        clonedContext.ShouldNotBeSameAs(context);
        clonedContext.Envelope.ShouldBeSameAs(newEnvelope);
        clonedContext.Consumer.ShouldBeSameAs(context.Consumer);
        clonedContext.SequenceStore.ShouldBeSameAs(context.SequenceStore);
        clonedContext.Pipeline.ShouldBeSameAs(context.Pipeline);
        clonedContext.ServiceProvider.ShouldBeSameAs(context.ServiceProvider);
        clonedContext.CurrentStepIndex.ShouldBe(context.CurrentStepIndex);
        clonedContext.Incarnation.ShouldBeSameAs(context.Incarnation);
    }

    [Fact]
    public async Task IsRollbackPrevented_ShouldReturnTrue_WhenTransactionIsCommitted()
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transactionManager = new(
            transactionContext,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager);

        context.IsRollbackPrevented.ShouldBeFalse();

        await transactionManager.CommitAsync();

        context.IsRollbackPrevented.ShouldBeTrue();
    }

    [Fact]
    public void Incarnation_ShouldBeTheOneProcessingTheMessage_WhenChannelIsRestarted()
    {
        IConsumer consumer = Substitute.For<IConsumer>();
        ChannelIncarnation incarnation = new(consumer);
        using SequenceStore sequenceStore = new(new SilverbackLoggerSubstitute<SequenceStore>()) { Incarnation = incarnation };
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: sequenceStore);

        // The store is reused by the next incarnation of the channel
        sequenceStore.Incarnation = new ChannelIncarnation(consumer);

        context.Incarnation.ShouldBeSameAs(incarnation);
        context.Clone().Incarnation.ShouldBeSameAs(incarnation);
    }

    [Fact]
    public void Dispose_ShouldDisposeServiceScope()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope);

        context.Dispose();

        serviceScope.Received(1).Dispose();
    }

    [Fact]
    public void ReplaceServiceScope_ShouldDisposePreviousServiceScope()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope1 = Substitute.For<IServiceScope>();
        IServiceScope serviceScope2 = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope1);

        context.ReplaceServiceScope(serviceScope2);

        serviceScope1.Received(1).Dispose();
        serviceScope2.DidNotReceive().Dispose();
        context.ServiceProvider.ShouldBeSameAs(serviceScope2.ServiceProvider);
    }

    [Fact]
    public void LeaseServiceScope_ShouldDisposeServiceScope_WhenContextAndLeaseAreDisposed()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope);

        IDisposable? lease = context.LeaseServiceScope();
        context.Dispose();

        serviceScope.DidNotReceive().Dispose();

        lease.ShouldNotBeNull();
        lease.Dispose();

        serviceScope.Received(1).Dispose();
    }

    [Fact]
    public void LeaseServiceScope_ShouldDisposeServiceScope_WhenLeaseIsReleasedBeforeContext()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope);

        IDisposable? lease = context.LeaseServiceScope();
        lease.ShouldNotBeNull();
        lease.Dispose();

        serviceScope.DidNotReceive().Dispose();

        context.Dispose();

        serviceScope.Received(1).Dispose();
    }

    [Fact]
    public void LeaseServiceScope_ShouldReleaseScopeOnlyOnce_WhenLeaseIsDisposedTwice()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope);

        IDisposable? lease1 = context.LeaseServiceScope();
        IDisposable? lease2 = context.LeaseServiceScope();
        lease1.ShouldNotBeNull();
        lease2.ShouldNotBeNull();
        lease1.Dispose();
        lease1.Dispose();
        context.Dispose();

        serviceScope.DidNotReceive().Dispose();

        lease2.Dispose();

        serviceScope.Received(1).Dispose();
    }

    [Fact]
    public void LeaseServiceScope_ShouldKeepLeasedScope_WhenServiceScopeIsReplaced()
    {
        ConsumerPipelineContext context = CreateContext();
        IServiceScope serviceScope1 = Substitute.For<IServiceScope>();
        IServiceScope serviceScope2 = Substitute.For<IServiceScope>();
        context.ReplaceServiceScope(serviceScope1);
        IDisposable? lease = context.LeaseServiceScope();

        context.ReplaceServiceScope(serviceScope2);

        serviceScope1.DidNotReceive().Dispose();

        lease.ShouldNotBeNull();
        lease.Dispose();

        serviceScope1.Received(1).Dispose();
        serviceScope2.DidNotReceive().Dispose();
    }

    [Fact]
    public void LeaseServiceScope_ShouldReturnNull_WhenContextDoesNotOwnServiceScope()
    {
        ConsumerPipelineContext context = CreateContext();

        IDisposable? lease = context.LeaseServiceScope();

        lease.ShouldBeNull();
    }

    [Fact]
    public void LeaseServiceScope_ShouldThrow_WhenContextIsDisposed()
    {
        ConsumerPipelineContext context = CreateContext();
        context.ReplaceServiceScope(Substitute.For<IServiceScope>());
        context.Dispose();

        Action act = () => context.LeaseServiceScope();

        act.ShouldThrow<ObjectDisposedException>();
    }

    [Fact]
    public void GetRequiredSequence_ShouldReturnSequence()
    {
        ConsumerPipelineContext context = CreateContext();
        ISequence sequence = Substitute.For<ISequence>();
        context.SetSequence(sequence, true);

        ISequence requiredSequence = context.GetRequiredSequence();

        requiredSequence.ShouldBeSameAs(sequence);
    }

    [Fact]
    public void GetRequiredSequence_ShouldThrow_WhenMessageDoesNotBelongToSequence()
    {
        ConsumerPipelineContext context = CreateContext();

        Action act = () => context.GetRequiredSequence();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The message doesn't belong to a sequence.");
    }

    [Fact]
    public void TransactionManager_ShouldThrow_WhenAlreadyInitialized()
    {
        ConsumerPipelineContext context = CreateContext();
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        context.TransactionManager = transactionManager;

        Action act = () => context.TransactionManager = Substitute.For<IConsumerTransactionManager>();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The transaction manager is already initialized.");
        context.TransactionManager.ShouldBeSameAs(transactionManager);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetRollbackIdentifiers_ShouldIncludeEnvelopeAndSequence_AndOtherPendingSequencesUnlessCommitIsCumulative(bool isCumulative)
    {
        TestOffset envelopeIdentifier = new("topic", "3");
        TestOffset sequenceIdentifier = new("topic", "2");
        TestOffset pendingSequenceIdentifier = new("topic", "5");

        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        envelope.BrokerMessageIdentifier.Returns(envelopeIdentifier);

        // The sequence doesn't track the failed message, which must be rolled back anyway
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetRollbackIdentifiers().Returns([sequenceIdentifier]);

        ISequence pendingSequence = Substitute.For<ISequence>();
        pendingSequence.GetRollbackIdentifiers().Returns([pendingSequenceIdentifier]);

        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        sequenceStore.GetPendingSequences().Returns([sequence, pendingSequence]);

        IConsumer consumer = isCumulative ? CreateCumulativeConsumer() : Substitute.For<IConsumer>();
        ConsumerPipelineContext context = new(envelope, consumer, sequenceStore, [], Substitute.For<IServiceProvider>());
        context.SetSequence(sequence, false);

        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = context.GetRollbackIdentifiers();

        TestOffset[] otherIdentifiers = isCumulative ? [] : [pendingSequenceIdentifier];
        identifiers.ShouldBe([envelopeIdentifier, sequenceIdentifier, .. otherIdentifiers], ignoreOrder: true);
        sequence.Received(1).GetRollbackIdentifiers();
    }

    [Fact]
    public void MessageContext_ShouldReturnContextOfFirstChunk_WhenMessageWasAssembled()
    {
        ConsumerPipelineContext firstContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        context.MessageContext.ShouldBeSameAs(context);

        context.ChunkedMessage = new BufferedChunkedMessage(
            new ChunkedMessageKey("topic", "key"),
            2,
            firstContext,
            Substitute.For<ISilverbackLogger>());

        context.MessageContext.ShouldBeSameAs(firstContext);
    }

    [Fact]
    public void GetIdentifiers_ShouldReturnAllChunks_WhenMessageWasAssembled()
    {
        TestOffset[] identifiers = [new("topic", "1"), new("topic", "3")];
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>(),
            identifier: identifiers[0]);
        BufferedChunkedMessage message = new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, []), identifiers[0]);
        message.Add(new BufferedChunk(message, 1, []), identifiers[1]);

        message.Assemble();

        context.GetCommitIdentifiers().ShouldBe(identifiers);
        context.GetRollbackIdentifiers().ShouldBe(identifiers, ignoreOrder: true);
    }

    [Fact]
    public void GetCommitIdentifiers_ShouldReturnWholeSequence_WhenStartedByAssembledMessage()
    {
        TestOffset[] identifiers = [new("topic", "1"), new("topic", "2"), new("topic", "3")];
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(identifier: identifiers[0]);
        BufferedChunkedMessage message = new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, []), identifiers[0]);
        message.Add(new BufferedChunk(message, 1, []), identifiers[1]);
        context.ChunkedMessage = message;
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetCommitIdentifiers().Returns(identifiers);
        context.SetSequence(sequence, true);

        context.GetCommitIdentifiers().ShouldBe(identifiers);
    }

    [Fact]
    public void GetCommitIdentifiers_ShouldReturnOnlyLastChunk_WhenCommitIsCumulative()
    {
        TestOffset[] identifiers = [new("test", "1"), new("test", "2")];
        ConsumerPipelineContext context = CreateContext(CreateCumulativeConsumer(), new SequenceStore(Substitute.For<ISilverbackLogger>()), "1");
        BufferedChunkedMessage message = new(new ChunkedMessageKey("test", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, []), identifiers[0]);
        message.Add(new BufferedChunk(message, 1, []), identifiers[1]);

        message.Assemble();

        context.GetCommitIdentifiers().ShouldBe([identifiers[1]]);
        context.GetRollbackIdentifiers().ShouldBe(identifiers, ignoreOrder: true);
    }

    [Theory]
    [InlineData("open message", true)]
    [InlineData("no open message", false)]
    [InlineData("other source", false)]
    [InlineData("missing key", false)]
    [InlineData("message in sequence", false)]
    [InlineData("message in stream", false)]
    [InlineData("not cumulative commit", false)]
    [InlineData("not assembling consumer", false)]
    public void GetOpenChunkedMessage_ShouldReturnMessageOnlyIfPrecedingInSameSource(string scenario, bool isExpected)
    {
        IConsumer consumer = scenario switch
        {
            "not cumulative commit" => RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>(),
            "not assembling consumer" => RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>(),
            _ => CreateCumulativeConsumer()
        };

        if (scenario == "missing key")
            ((ChunkAssemblingConsumer)consumer).IsKeyRequired = true;

        ChannelIncarnation incarnation = new(consumer);
        SequenceStore sequenceStore = new(Substitute.For<ISilverbackLogger>()) { Incarnation = incarnation };
        ConsumerPipelineContext context = CreateContext(consumer, sequenceStore, "2");
        BufferedChunkedMessage message = new(
            new ChunkedMessageKey(scenario == "other source" ? "other" : "test", "key"),
            2,
            CreateContext(consumer, sequenceStore, "1"),
            Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, []), new TestOffset("test", "1"));

        if (scenario != "no open message")
            incarnation.ChunkedMessages.Add(message);

        if (scenario == "message in sequence")
            context.SetSequence(Substitute.For<ISequence>(), false);
        else if (scenario == "message in stream")
            context.UnboundedSequence = Substitute.For<ISequence>();

        context.GetOpenChunkedMessage().ShouldBe(isExpected ? message : null);
        context.GetRollbackIdentifiers().Contains(new TestOffset("test", "1")).ShouldBe(isExpected);
    }

    // The messages of a sequence join it once processed, while a single one joins its transaction only when its outcome is reported
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetUnresolvedIdentifiers_ShouldReturnMessageNotJoinedYetOnlyIfNotInSequence(bool isInSequence)
    {
        TestOffset offset = new("test", "1");
        TestOffset joinedOffset = new("test", "2");
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            identifier: offset,
            sequence: isInSequence ? Substitute.For<ISequence>() : null);
        context.Incarnation.Ledger.Add(new BrokerMessage(offset));
        context.Incarnation.Ledger.Add(new BrokerMessage(joinedOffset));
        context.JoinTransaction(joinedOffset).ShouldBeFalse();

        context.GetUnresolvedIdentifiers().ShouldBe(isInSequence ? [joinedOffset] : [joinedOffset, offset]);
    }

    [Theory]
    [InlineData("no sequence", false)]
    [InlineData("pending", false)]
    [InlineData("pending while repositioned", true)]
    [InlineData("completing while repositioned", false)]
    [InlineData("complete while repositioned", false)]
    [InlineData("aborted by consumer", true)]
    [InlineData("disposed", true)]
    [InlineData("left by subscriber", false)]
    [InlineData("failed", false)]
    [InlineData("pending batch while repositioned", false)]
    public void IsInCanceledSequence_ShouldReturnTrueOnlyIfSequenceIsConsumedAgain(string state, bool expected)
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            endpoint: new TestConsumerEndpoint(
                "test",
                new TestConsumerEndpointConfiguration("test") { Batch = new BatchSettings { Size = 3 } }));

        if (state.EndsWith("while repositioned", StringComparison.Ordinal))
            context.Incarnation.NotifyRepositioned();

        if (state == "pending batch while repositioned")
        {
            context.SetSequence(new BatchSequence("batch", context), true);
        }
        else if (state != "no sequence")
        {
            SequenceAbortReason abortReason = state switch
            {
                "aborted by consumer" => SequenceAbortReason.ConsumerAborted,
                "disposed" => SequenceAbortReason.Disposing,
                "left by subscriber" => SequenceAbortReason.EnumerationAborted,
                "failed" => SequenceAbortReason.Error,
                _ => SequenceAbortReason.None
            };
            ISequence sequence = Substitute.For<ISequence>();
            sequence.IsPending.Returns(state is "pending" or "pending while repositioned" or "completing while repositioned");
            sequence.IsCompleting.Returns(state == "completing while repositioned");
            sequence.IsComplete.Returns(state == "complete while repositioned");
            sequence.IsAborted.Returns(abortReason != SequenceAbortReason.None);
            sequence.AbortReason.Returns(abortReason);
            context.SetSequence(sequence, true);
        }

        context.IsInCanceledSequence().ShouldBe(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitSkippedAsync_ShouldCommitOnlyIfCommitIsCumulative(bool isCommitCumulative)
    {
        RequestHandlingConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        IBrokerMessageIdentifier[] identifiers = [new TestOffset("test", "1")];

        await context.CommitSkippedAsync(identifiers);

        await consumer.Received(isCommitCumulative ? 1 : 0).CommitSkippedAsync(identifiers);
    }

    [Fact]
    public void Clone_ShouldShareDeliveryTransaction()
    {
        ConsumerPipelineContext context = CreateContext();

        context.Clone(Substitute.For<IInboundEnvelope>()).DeliveryTransaction.ShouldBeSameAs(context.DeliveryTransaction);
        CreateContext().DeliveryTransaction.ShouldNotBeSameAs(context.DeliveryTransaction);
    }

    private static CumulativeChunkAssemblingConsumer CreateCumulativeConsumer() =>
        RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();

    private static ConsumerPipelineContext CreateContext(IConsumer consumer, ISequenceStore sequenceStore, string offset) =>
        ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            sequenceStore: sequenceStore,
            identifier: new TestOffset("test", offset));

    private static ConsumerPipelineContext CreateContext() => new(
        Substitute.For<IInboundEnvelope>(),
        Substitute.For<IConsumer>(),
        Substitute.For<ISequenceStore>(),
        [],
        Substitute.For<IServiceProvider>());
}
