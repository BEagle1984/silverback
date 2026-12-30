// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Consuming.Transaction;

public class ConsumerTransactionManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollbackAsync_ShouldRequestStop_WhenStoppingConsumer(bool stopConsuming)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await transaction.RollbackAsync(null, stopConsuming: stopConsuming);

        context.Incarnation.IsStopRequested.ShouldBe(stopConsuming);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestConsumerStop_ShouldLetConsumerDecide(bool isCanceled)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(isCanceled));

        transaction.RequestConsumerStop();

        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void IsStopCancellation_ShouldReturnTrue_WhenStoppingOrEnding(bool isStopping, bool isEnding, bool expected)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(isStopping));

        if (isEnding)
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        transaction.IsStopCancellation(new OperationCanceledException()).ShouldBe(expected);
        transaction.IsStopCancellation(new InvalidOperationException()).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task IsStopCancellation_ShouldIgnoreEnding_WhenCommitted(bool isStopping, bool expected)
    {
        using ConsumerPipelineContext context = new(
            Substitute.For<IInboundEnvelope>(),
            RequestHandlingConsumer.CreateSubstitute(),
            Substitute.For<ISequenceStore>(),
            [],
            Substitute.For<IServiceProvider>());
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(isStopping));
        context.TransactionManager = transaction;
        context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        await transaction.CommitAsync();

        transaction.IsStopCancellation(new OperationCanceledException()).ShouldBe(expected);
    }

    // The messages would otherwise be skipped by the next incarnation, which could begin after them
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollbackAsync_ShouldRollBackConsumerAndRethrow_WhenAbortingHandlerFails(bool stopConsuming)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);
        transaction.Aborting.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));

        Task Act() => transaction.RollbackAsync(new InvalidOperationException("test"), stopConsuming: stopConsuming);

        AggregateException exception = await Should.ThrowAsync<AggregateException>(Act);
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldBe("Handler failed.");
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.AbortedCount.ShouldBe(0);

        if (stopConsuming)
            context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        else
            context.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAsync_ShouldThrowExceptionOfAbortingHandler_WhenConsumerRollbackFailsAsWell(bool stopConsuming)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        transaction.Aborting.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));
        context.Consumer.RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("Rollback failed.")));

        Task Act() => transaction.RollbackAsync(new InvalidOperationException("test"), stopConsuming: stopConsuming);

        AggregateException exception = await Should.ThrowAsync<AggregateException>(Act);
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldBe("Handler failed.");
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldNotCommitConsumer_WhenAbortingHandlerFailsWhileCommittingConsumer()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        transaction.Aborting.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));

        Task Act() => transaction.RollbackAsync(new InvalidOperationException("test"), commitConsumer: true);

        await Should.ThrowAsync<AggregateException>(Act);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Fact]
    public async Task RollbackAndStopConsumerAfterFailureAsync_ShouldRollBackWithoutCommittingAndStopConsumer()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await transaction.RollbackAndStopConsumerAfterFailureAsync(new InvalidOperationException("test"));

        counter.AbortingCount.ShouldBe(1);
        counter.AbortedCount.ShouldBe(1);
        counter.SkippingCount.ShouldBe(0);
        transaction.IsConsumerRolledBack.ShouldBeTrue();
        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData("rolled back")]
    [InlineData("skipped")]
    [InlineData("rollback failed")]
    [InlineData("committed")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAndStopConsumerAfterFailureAsync_ShouldOnlyStopConsumer_WhenTransactionAlreadyCompleted(string scenario)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        // The error policy completed the transaction before the error handling failed (e.g., a callback failed afterwards)
        switch (scenario)
        {
            case "rolled back":
                await transaction.RollbackAsync(null, stopConsuming: false);
                break;
            case "skipped":
                await transaction.RollbackAsync(null, true);
                break;
            case "rollback failed":
                context.Consumer.RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
                    .Returns(_ => ValueTask.FromException(new InvalidOperationException("Rollback failed.")));
                await Should.ThrowAsync<InvalidOperationException>(() => transaction.RollbackAsync(null, stopConsuming: false));
                break;
            default:
                await transaction.CommitAsync();
                break;
        }

        EventsCounter counter = new(transaction);
        context.Consumer.ClearReceivedCalls();

        await transaction.RollbackAndStopConsumerAfterFailureAsync(new InvalidOperationException("test"));

        counter.AbortingCount.ShouldBe(0);
        counter.AbortedCount.ShouldBe(0);
        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAndStopConsumerAfterFailureAsync_ShouldRollBack_WhenCommitFailed()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
        await Should.ThrowAsync<InvalidOperationException>(transaction.CommitAsync);

        await transaction.RollbackAndStopConsumerAfterFailureAsync(new InvalidOperationException("test"));

        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData("aborting handler failed")]
    [InlineData("consumer rollback failed")]
    [InlineData("aborted handler failed")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAndStopConsumerAfterFailureAsync_ShouldStopConsumerAndLogWithoutThrowing_WhenRollbackFails(string scenario)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        SilverbackLoggerSubstitute<ConsumerTransactionManager> logger = new();
        ConsumerTransactionManager transaction = new(context, logger);

        switch (scenario)
        {
            case "aborting handler failed":
                transaction.Aborting.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));
                break;
            case "consumer rollback failed":
                context.Consumer.RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
                    .Returns(_ => ValueTask.FromException(new InvalidOperationException("Rollback failed.")));
                break;
            default:
                transaction.Aborted.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));
                break;
        }

        // Doesn't throw, so that the caller rethrows the exception of the failed error handling instead
        await transaction.RollbackAndStopConsumerAfterFailureAsync(new InvalidOperationException("test"));

        transaction.IsConsumerRolledBack.ShouldBeTrue();
        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());

        // The rollback failure is logged, since nothing else logs the exceptions thrown by the Aborting and Aborted handlers
        logger.Received(
            LogLevel.Warning,
            scenario.EndsWith("handler failed", StringComparison.Ordinal) ? typeof(AggregateException) : typeof(InvalidOperationException),
            eventId: 1063);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RollbackAsync_ShouldSetIsConsumerRolledBack_WhenNotCommittingConsumer(bool commitConsumer, bool expectedIsConsumerRolledBack)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        transaction.IsConsumerRolledBack.ShouldBeFalse();

        await transaction.RollbackAsync(null, commitConsumer, stopConsuming: false);

        transaction.IsConsumerRolledBack.ShouldBe(expectedIsConsumerRolledBack);
    }

    [Fact]
    public async Task CommitAsync_ShouldNotSetIsConsumerRolledBack()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await transaction.CommitAsync();

        transaction.IsConsumerRolledBack.ShouldBeFalse();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAsync_ShouldRollback_WhenCommitFailed()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));

        await Should.ThrowAsync<InvalidOperationException>(transaction.CommitAsync);

        bool rolledBack = await transaction.RollbackAsync(null);

        rolledBack.ShouldBeTrue();
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAsync_ShouldRollback_WhenCommitCanceled()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromCanceled(new CancellationToken(true)));

        await Should.ThrowAsync<OperationCanceledException>(transaction.CommitAsync);

        bool rolledBack = await transaction.RollbackAsync(null);

        rolledBack.ShouldBeTrue();
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldThrow_WhenCommittedHandlerFailed()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        transaction.Committed.AddHandler(_ => throw new InvalidOperationException("Test"));

        await Should.ThrowAsync<InvalidOperationException>(transaction.CommitAsync);

        Task<bool> Act() => transaction.RollbackAsync(null);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(Act);

        exception.Message.ShouldBe("The transaction already completed.");
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAsync_ShouldThrow_WhenCommitIsPending()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        TaskCompletionSource releaseCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => new ValueTask(releaseCommit.Task));

        Task commit = transaction.CommitAsync();

        Task<bool> Act() => transaction.RollbackAsync(null);

        await Should.ThrowAsync<InvalidOperationException>(Act);
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());

        releaseCommit.SetResult();
        await commit;
    }

    [Fact]
    public async Task RollbackAsync_ShouldThrow_WhenAlreadyCommitted()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await transaction.CommitAsync();

        Task<bool> Act() => transaction.RollbackAsync(null);

        await Should.ThrowAsync<InvalidOperationException>(Act);
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldCommit_WhenCommittingConsumerAndNoSequenceIsPending()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await transaction.RollbackAsync(null, commitConsumer: true);

        IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single() == identifier));
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task RollbackAsync_ShouldRaiseSkippingBetweenAbortingAndAbortedBeforeCommitting_WhenCommittingConsumer()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);
        List<string> calls = [];
        ConsumerPipelineContext? skippingContext = null;
        transaction.Aborting.AddHandler(_ =>
        {
            calls.Add("aborting");
            return ValueTask.CompletedTask;
        });
        transaction.Skipping.AddHandler(pipelineContext =>
        {
            skippingContext = pipelineContext;
            calls.Add("skipping");
            return ValueTask.CompletedTask;
        });
        transaction.Aborted.AddHandler(_ =>
        {
            calls.Add("aborted");
            return ValueTask.CompletedTask;
        });
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>()).Returns(_ =>
        {
            calls.Add("commit");
            return ValueTask.CompletedTask;
        });

        await transaction.RollbackAsync(null, commitConsumer: true);

        // The commit events aren't raised: the transaction is aborted
        calls.ShouldBe(["aborting", "skipping", "commit", "aborted"]);
        skippingContext.ShouldBeSameAs(context);
        counter.CommittingCount.ShouldBe(0);
        counter.CommittedCount.ShouldBe(0);
        counter.AbortingCount.ShouldBe(1);
        counter.AbortedCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollbackAsync_ShouldNotRaiseSkipping_WhenNotCommittingConsumer(bool stopConsuming)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await transaction.RollbackAsync(null, stopConsuming: stopConsuming);

        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(0);
        counter.CommittingCount.ShouldBe(0);
        counter.AbortedCount.ShouldBe(1);
    }

    [Fact]
    public async Task CommitAsync_ShouldNotRaiseSkipping()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await transaction.CommitAsync();

        counter.SkippingCount.ShouldBe(0);
        counter.CommittingCount.ShouldBe(1);
        counter.CommittedCount.ShouldBe(1);
    }

    [Fact]
    public async Task RollbackAsync_ShouldThrowWithoutCommitting_WhenSkippingHandlerFails()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);
        transaction.Skipping.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));

        Task<bool> Act() => transaction.RollbackAsync(null, commitConsumer: true);

        // The error policies handle the failed rollback (e.g. the skip policy reconnects the consumer)
        AggregateException exception = await Should.ThrowAsync<AggregateException>(Act);
        exception.InnerExceptions.ShouldHaveSingleItem().Message.ShouldBe("Handler failed.");
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.AbortedCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("stopping")]
    [InlineData("stop requested")]
    public async Task RollbackAsync_ShouldCommitUnlessStopping_WhenCommittingConsumerAndNoSequenceIsPending(string consumerState)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using CancellationTokenSource stoppingTokenSource = new();
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            stoppingTokenSource.Token);
        EventsCounter counter = new(transaction);

        // The stop removes the pending sequences from the store without rolling them back, and a failed one requests the stop: the commit
        // could commit their messages
        if (consumerState == "stopping")
            await stoppingTokenSource.CancelAsync();
        else if (consumerState == "stop requested")
            context.Incarnation.RequestStop();

        await transaction.RollbackAsync(null, commitConsumer: true);

        int expectedCalls = consumerState == "running" ? 1 : 0;
        await context.Consumer.Received(expectedCalls).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(expectedCalls);
    }

    // The ending removes the sequences it aborts from the store, without committing them: the commit of a later message would commit them if
    // it's cumulative, while the message isn't acknowledged by anything else otherwise
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RollbackAsync_ShouldCommitMessageWhileEndingOnlyIfCommitIsNotCumulative_WhenCommittingConsumer(
        bool isCommitCumulative,
        bool expectedIsCommitted)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);
        context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        await transaction.RollbackAsync(null, commitConsumer: true);

        int expectedCalls = expectedIsCommitted ? 1 : 0;
        await consumer.Received(expectedCalls).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(expectedCalls);
    }

    // The chunks received before the message would be committed as well
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task RollbackAsync_ShouldCommitMessageOnlyIfNotCommittingIncompleteChunkedMessage_WhenCommittingConsumer(
        bool isCommitCumulative,
        bool isChunkedMessageOpen,
        bool expectedIsCommitted)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>()
            : RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        if (isChunkedMessageOpen)
        {
            context.Incarnation.ChunkedMessages.Add(
                new BufferedChunkedMessage(
                    new ChunkedMessageKey("test", "key"),
                    2,
                    ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer),
                    Substitute.For<ISilverbackLogger>()));
        }

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.Received(expectedIsCommitted ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RollbackAsync_ShouldCommitChunkedMessageOnlyIfNotCommittingOtherSequences_WhenCommittingConsumer(
        bool isCommitCumulative,
        bool expectedIsCommitted)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>()
            : RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();
        using ConsumerPipelineContext otherSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        BufferedChunkedMessage message = new(new ChunkedMessageKey("test", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, [1]), context.Envelope.BrokerMessageIdentifier);
        context.ChunkedMessage = message;
        await store.AddAsync(new ChunkSequence("other", 5, otherSequenceContext));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.Received(expectedIsCommitted ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    // The message is consumed again because of the stop or the ending, while with another sequence just pending it's still handled. The failed
    // attempts of a sequence are counted for its first message, while its commit refers to the last one. If the commit isn't cumulative, only
    // the message skipped while stopping isn't committed.
    [Theory]
    [InlineData(true, "running", false, false)]
    [InlineData(true, "running", true, false)]
    [InlineData(true, "other sequence pending", false, false)]
    [InlineData(true, "other sequence pending", true, false)]
    [InlineData(true, "stopping", false, true)]
    [InlineData(true, "stopping", true, true)]
    [InlineData(true, "stop requested", false, true)]
    [InlineData(true, "stop requested", true, true)]
    [InlineData(true, "ending", false, true)]
    [InlineData(true, "ending", true, true)]
    [InlineData(false, "stopping", false, true)]
    [InlineData(false, "stopping", true, false)]
    [InlineData(false, "stop requested", false, true)]
    [InlineData(false, "stop requested", true, false)]
    [InlineData(false, "ending", false, false)]
    [InlineData(false, "ending", true, false)]
    public async Task RollbackAsync_ShouldResetFailedAttemptsOnlyIfStoppingOrEnding_WhenCommittingConsumer(
        bool isCommitCumulative,
        string state,
        bool isSequence,
        bool expectedIsReset)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        RequestHandlingConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        using ConsumerPipelineContext otherSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        using CancellationTokenSource stoppingTokenSource = new();
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            stoppingTokenSource.Token);
        IBrokerMessageIdentifier messageIdentifier = context.Envelope.BrokerMessageIdentifier;

        if (isSequence)
            context.SetSequence(await store.AddAsync(new ChunkSequence("skipped", 5, context)), true);

        switch (state)
        {
            case "other sequence pending":
                await store.AddAsync(new ChunkSequence("other", 5, otherSequenceContext));
                break;
            case "stopping":
                await stoppingTokenSource.CancelAsync();
                break;
            case "stop requested":
                context.Incarnation.RequestStop();
                break;
            case "ending":
                context.Incarnation.ReadCancellationToken = new CancellationToken(true);
                break;
        }

        await transaction.RollbackAsync(null, commitConsumer: true);

        consumer.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IConsumerRequestHandler.ResetFailedAttempts))
            .Select(call => call.GetArguments().Single())
            .ShouldBe(expectedIsReset ? [messageIdentifier] : []);
    }

    [Fact]
    public async Task RollbackAsync_ShouldDeferCommit_WhenConsumerCannotResetFailedAttempts()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = Substitute.For<IConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(true));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldNotResetFailedAttempts_WhenNotCommittingConsumer()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        // The retry policy relies on the count when the message is consumed again
        await transaction.RollbackAsync(null, stopConsuming: false);

        consumer.DidNotReceive().ResetFailedAttempts(Arg.Any<IBrokerMessageIdentifier>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The store is read before the context is disposed")]
    [SuppressMessage("ReSharper", "GenericEnumeratorNotDisposed", Justification = "Disposed by the code under test")]
    public async Task RollbackAsync_ShouldNotCommit_WhenEndingRemovesOtherSequenceWhileCheckingStore(bool isSequenceSkipped)
    {
        ISequenceStore store = Substitute.For<ISequenceStore>();
        IConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        if (isSequenceSkipped)
            context.SetSequence(new ChunkSequence("skipped", 5, context), true);

        // The ending begins and aborts the other sequence right before the store is read
        store.GetEnumerator().Returns(_ =>
        {
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);
            return Enumerable.Empty<ISequence>().GetEnumerator();
        });

        await transaction.RollbackAsync(null, commitConsumer: true);

        context.Incarnation.IsEnding.ShouldBeTrue();
        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData(false, false, "running", true)]
    [InlineData(false, true, "running", true)]
    [InlineData(false, true, "stopping", true)]
    [InlineData(false, true, "stop requested", true)]
    [InlineData(false, true, "ending", true)]
    [InlineData(true, false, "running", true)]
    [InlineData(true, true, "running", false)]
    [InlineData(true, false, "stopping", false)]
    [InlineData(true, false, "stop requested", false)]
    [InlineData(true, false, "ending", false)]
    public async Task RollbackAsync_ShouldCommitSequenceOnlyIfNotCommittingOtherSequences_WhenCommittingConsumer(
        bool isCommitCumulative,
        bool isOtherSequencePending,
        string consumerState,
        bool expectedIsCommitted)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        using ConsumerPipelineContext otherSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        using CancellationTokenSource stoppingTokenSource = new();
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            stoppingTokenSource.Token);
        EventsCounter counter = new(transaction);

        // The skipped sequence itself doesn't count
        ChunkSequence skippedSequence = await store.AddAsync(new ChunkSequence("skipped", 5, context));
        context.SetSequence(skippedSequence, true);

        if (isOtherSequencePending)
            await store.AddAsync(new ChunkSequence("other", 5, otherSequenceContext));

        if (consumerState == "stopping")
            await stoppingTokenSource.CancelAsync();
        else if (consumerState == "stop requested")
            context.Incarnation.RequestStop();
        else if (consumerState == "ending")
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        await transaction.RollbackAsync(null, commitConsumer: true);

        // With Kafka the commit would implicitly commit the other sequence (or the one that failed or was aborted by the stop), while with
        // MQTT nothing else would acknowledge the messages of the skipped sequence
        await consumer.Received(expectedIsCommitted ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(expectedIsCommitted ? 1 : 0);
        counter.CommittingCount.ShouldBe(0);
        counter.CommittedCount.ShouldBe(0);
    }

    [Fact]
    public async Task RollbackAsync_ShouldCommitChunkedMessage_WhenCommittingConsumerAndOtherSequenceIsPending()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        using ConsumerPipelineContext otherSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.ChunkedMessage = new BufferedChunkedMessage(
            new ChunkedMessageKey("topic", "key"),
            2,
            context,
            Substitute.For<ISilverbackLogger>());
        await store.AddAsync(new ChunkSequence("other", 5, otherSequenceContext));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData("consuming", true, true)]
    [InlineData("consuming", false, true)]
    [InlineData("token of first chunk canceled", true, true)]
    [InlineData("token of first chunk canceled", false, true)]
    [InlineData("stopping", true, false)]
    [InlineData("stopping", false, true)]
    [InlineData("stop requested", true, false)]
    [InlineData("stop requested", false, true)]
    public async Task RollbackAsync_ShouldNotCommitChunkedMessage_WhenCompleteAndConsumerIsStopping(
        string scenario,
        bool isComplete,
        bool expectedIsCommitted)
    {
        ChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            stoppingToken: new CancellationToken(scenario == "stopping"));

        // The token that a behavior passed on for the first chunk only, and canceled once the pipeline of that chunk returned
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(scenario == "token of first chunk canceled"));
        EventsCounter counter = new(transaction);
        BufferedChunkedMessage message = new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        context.ChunkedMessage = message;

        if (isComplete)
            message.Assemble();

        if (scenario == "stop requested")
            context.Incarnation.RequestStop(context.Envelope.BrokerMessageIdentifier);

        // The exception doesn't matter: a custom error policy might not pass it
        await transaction.RollbackAsync(
            scenario == "token of first chunk canceled" ? new InvalidOperationException("Failed.") : null,
            commitConsumer: true);

        // The complete message is consumed again after the stop, like a message that isn't chunked, unlike the incomplete one
        await consumer.Received(expectedIsCommitted ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(expectedIsCommitted ? 1 : 0);
        consumer.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IConsumerRequestHandler.ResetFailedAttempts))
            .ShouldBe(expectedIsCommitted ? 0 : 1);
    }

    [Fact]
    public async Task RollbackAsync_ShouldCommitSequenceStartedByChunkedMessage_WhenCommittingConsumerAndConsumerIsStopping()
    {
        ChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            stoppingToken: new CancellationToken(true));
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        BufferedChunkedMessage message = new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());
        context.ChunkedMessage = message;
        message.Assemble();
        context.SetSequence(Substitute.For<ISequence>(), true);

        await transaction.RollbackAsync(null, commitConsumer: true);

        // Like any other sequence, unlike the chunked message alone
        await consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldNotCommit_WhenCommittingConsumerAndSequenceIsPending()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await store.AddAsync(new ChunkSequence("123", 5, sequenceContext));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAsync_ShouldCommitOnlyIfSequenceIsResolved_WhenCommittingConsumerAndCompleteSequenceIsInStore(bool isResolved)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        // E.g. a batch completed by its max wait time, while being processed or handled by its error policies
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        TestSequence sequence = new(sequenceContext);
        await store.AddAsync(sequence);
        await sequence.CompleteFromTestAsync();
        sequence.IsPending.ShouldBeFalse();

        try
        {
            if (isResolved)
                ((ISequenceImplementation)sequence).NotifyProcessingCompleted();

            await transaction.RollbackAsync(null, commitConsumer: true);

            await context.Consumer.Received(isResolved ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            counter.SkippingCount.ShouldBe(isResolved ? 1 : 0);
        }
        finally
        {
            // The store disposal awaits the processing of the sequences
            ((ISequenceImplementation)sequence).NotifyProcessingCompleted();
        }
    }

    [Fact]
    public async Task RollbackAsync_ShouldCommit_WhenCommittingConsumerAndUnboundedSequenceIsPending()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await store.AddAsync(new UnboundedSequence("unbounded", sequenceContext));

        await transaction.RollbackAsync(null, commitConsumer: true);

        IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single() == identifier));
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task RollbackAsync_ShouldNotCommit_WhenCommittingConsumerAndSequenceIsPendingNextToUnboundedSequence()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext unboundedSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await store.AddAsync(new UnboundedSequence("unbounded", unboundedSequenceContext));
        await store.AddAsync(new ChunkSequence("123", 5, sequenceContext));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        counter.SkippingCount.ShouldBe(0);
    }

    [Fact]
    public async Task RollbackAsync_ShouldReturnFalse_WhenAlreadyCommittedAndNotThrowing()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await transaction.CommitAsync();

        bool rolledBack = await transaction.RollbackAsync(null, throwIfAlreadyCommitted: false);

        rolledBack.ShouldBeFalse();
    }

    [Fact]
    public async Task RollbackAsync_ShouldReturnFalse_WhenCalledSynchronouslyByCommittingHandler()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        Task<bool>? rollbackTask = null;
        transaction.Committing.AddHandler(_ =>
        {
            rollbackTask = transaction.RollbackAsync(null, throwIfAlreadyCommitted: false);
            return ValueTask.CompletedTask;
        });

        await transaction.CommitAsync();

        (await rollbackTask.ShouldNotBeNull()).ShouldBeFalse();
        transaction.IsConsumerRolledBack.ShouldBeFalse();
        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task CommitAsync_ShouldReturnPendingCommit_WhenCalledSynchronouslyByCommittingHandler()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter eventsCounter = new(transaction);
        Task? reentrantCommitTask = null;
        bool reentered = false;
        transaction.Committing.AddHandler(_ =>
        {
            // Guarded, since a commit started again would invoke the handler again
            if (!reentered)
            {
                reentered = true;
                reentrantCommitTask = transaction.CommitAsync();
            }

            return ValueTask.CompletedTask;
        });

        Task commitTask = transaction.CommitAsync();
        await commitTask;

        reentrantCommitTask.ShouldBeSameAs(commitTask);
        eventsCounter.CommittingCount.ShouldBe(1);
        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task CommitAsync_ShouldThrow_WhenAlreadyAborted()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);

        await transaction.RollbackAsync(null);

        Task Act() => transaction.CommitAsync();

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(Act);
        exception.Message.ShouldBe("The transaction already aborted.");
        counter.CommittingCount.ShouldBe(0);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData("unbounded", true)]
    [InlineData("unresolved", false)]
    [InlineData("resolved", true)]
    [InlineData("complete sequence not tracking its processing", true)]
    public async Task RollbackAsync_ShouldCommitSequenceOnlyIfOtherSequencesAreResolved_WhenCommittingConsumer(
        string scenario,
        bool expectedIsCommitted)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        IConsumer consumer = Substitute.For<CumulativeCommitConsumer>();
        using ConsumerPipelineContext otherSequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter counter = new(transaction);
        ChunkSequence skippedSequence = await store.AddAsync(new ChunkSequence("skipped", 5, context));
        context.SetSequence(skippedSequence, true);

        // The other sequences in the store don't prevent the commit when they're unbounded (their messages are committed one by one) and
        // when their processing is completed. A complete sequence whose processing isn't completed yet (e.g., a batch completed by its max
        // wait time) does.
        TestSequence? otherSequence = null;

        switch (scenario)
        {
            case "unbounded":
                await store.AddAsync(new UnboundedSequence("unbounded", otherSequenceContext));
                break;
            case "complete sequence not tracking its processing":
                ISequence sequence = Substitute.For<ISequence>();
                sequence.SequenceId.Returns("other");
                await store.AddAsync(sequence);
                break;
            default:
                otherSequence = await store.AddAsync(new TestSequence(otherSequenceContext));
                await otherSequence.CompleteFromTestAsync();

                if (scenario == "resolved")
                    ((ISequenceImplementation)otherSequence).NotifyProcessingCompleted();

                break;
        }

        try
        {
            await transaction.RollbackAsync(null, commitConsumer: true);

            await consumer.Received(expectedIsCommitted ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            await consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            counter.SkippingCount.ShouldBe(expectedIsCommitted ? 1 : 0);
        }
        finally
        {
            // The store disposal awaits the processing of the sequences
            if (otherSequence != null)
                ((ISequenceImplementation)otherSequence).NotifyProcessingCompleted();
        }
    }

    [Theory]
    [InlineData("commit", "Committed")]
    [InlineData("skip", "Skipped")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback runs before the disposal.")]
    public async Task CommitAsyncAndRollbackAsync_ShouldReportOutcomeRightBeforeCommittingConsumer(string operation, string expectedOutcome)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        DeliveryOutcome? outcomeInHandlers = null;
        DeliveryOutcome? outcomeInCommit = null;

        transaction.Committing.AddHandler(_ =>
        {
            outcomeInHandlers = context.DeliveryTransaction.Outcome;
            return ValueTask.CompletedTask;
        });

        transaction.Skipping.AddHandler(_ =>
        {
            outcomeInHandlers = context.DeliveryTransaction.Outcome;
            return ValueTask.CompletedTask;
        });

        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>()).Returns(_ =>
        {
            outcomeInCommit = context.DeliveryTransaction.Outcome;
            return ValueTask.CompletedTask;
        });

        if (operation == "commit")
            await transaction.CommitAsync();
        else
            await transaction.RollbackAsync(null, commitConsumer: true);

        // The handlers can still fail, in which case nothing is committed
        outcomeInHandlers.ShouldBeNull();
        outcomeInCommit.ToString().ShouldBe(expectedOutcome);
    }

    // The message that started the sequence is resolved nevertheless
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldCommitFirstMessageIfCommitIsCumulative_WhenSequenceWasNeverEnumerated(bool isCommitCumulative)
    {
        TestOffset offset = new("test", "1");
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        ISequence sequence = Substitute.For<ISequence>();
        sequence.GetCommitIdentifiers().Returns([]);
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            identifier: offset,
            sequence: sequence);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        await transaction.CommitAsync();

        await consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Contains(offset) == isCommitCumulative));
    }

    // E.g. a previous message was rolled back, while the commit was waiting for the Committing handlers
    [Fact]
    public async Task CommitAsync_ShouldNeitherCommitConsumerNorRaiseCommitted_WhenOutcomeIsRefused()
    {
        using ConsumerPipelineContext context = CreateContextRefusingOutcomes();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter eventsCounter = new(transaction);

        await transaction.CommitAsync();

        eventsCounter.CommittingCount.ShouldBe(1);
        eventsCounter.CommittedCount.ShouldBe(0);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());

        // The outcome is final nevertheless
        await Should.ThrowAsync<InvalidOperationException>(() => transaction.RollbackAsync(null));
    }

    [Fact]
    public async Task RollbackAsync_ShouldRaiseAbortedWithoutCommittingConsumer_WhenSkippedOutcomeIsRefused()
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = CreateContextRefusingOutcomes(store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        EventsCounter eventsCounter = new(transaction);

        await transaction.RollbackAsync(null, commitConsumer: true);

        eventsCounter.AbortedCount.ShouldBe(1);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    // The stop can have caused the failure
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAsync_ShouldReportReleasedInsteadOfSkipped_WhenConsumerIsStopping(bool isCumulative)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        RequestHandlingConsumer consumer = isCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        store.Incarnation = new ChannelIncarnation(consumer, new CancellationToken(true));
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(true));

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.DeliveryTransaction.Outcome.ShouldBe(DeliveryOutcome.Released);
    }

    [Theory]
    [InlineData("rollback", "RolledBack")]
    [InlineData("stop", "Stopped")]
    [InlineData("handler failed", "RolledBack")]
    public async Task RollbackAsync_ShouldReportOutcome_WhenNotCommittingConsumer(string scenario, string expectedOutcome)
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));

        if (scenario == "handler failed")
        {
            transaction.Aborting.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Handler failed.")));
            await Should.ThrowAsync<AggregateException>(() => transaction.RollbackAsync(null, stopConsuming: false));
        }
        else
        {
            await transaction.RollbackAsync(null, stopConsuming: scenario == "stop");
        }

        context.DeliveryTransaction.Outcome.ToString().ShouldBe(expectedOutcome);
        context.DeliveryTransaction.Deliveries.ShouldHaveSingleItem().Message.Identifier.ShouldBe(context.Envelope.BrokerMessageIdentifier);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The assertion runs before the context is disposed")]
    public async Task RollbackAsync_ShouldReportSkipped_WhenOtherSequencePreventsCommit(bool isEnding)
    {
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        CumulativeCommitConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        await store.AddAsync(new TestSequence(ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer)));
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        if (isEnding)
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        await transaction.RollbackAsync(null, commitConsumer: true);

        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await consumer.Received(1).CommitSkippedAsync(Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers =>
            identifiers.Single() == context.Envelope.BrokerMessageIdentifier));
        context.DeliveryTransaction.Outcome.ShouldBe(DeliveryOutcome.Skipped);
    }

    // Skipped only if nothing consumes the message again: the ending alone might be caused by the rollback of another message, and the token
    // passed along the pipeline might be canceled by a behavior (e.g. applying a timeout). The incomplete ones are never processed.
    [Theory]
    [InlineData("stop requested", "message", "Released")]
    [InlineData("stop requested", "sequence", "Released")]
    [InlineData("stop requested", "chunked message", "Released")]
    [InlineData("stop requested", "incomplete sequence", "Skipped")]
    [InlineData("stop requested", "incomplete chunked message", "Skipped")]
    [InlineData("stopping", "message", "Released")]
    [InlineData("stopping", "sequence", "Released")]
    [InlineData("repositioned", "message", "Released")]
    [InlineData("repositioned", "sequence", "Released")]
    [InlineData("revoked", "message", "Released")]
    [InlineData("revoked", "sequence", "Released")]
    [InlineData("revoked", "incomplete chunked message", "Skipped")]
    [InlineData("ending", "message", "Skipped")]
    [InlineData("ending", "sequence", "Skipped")]
    [InlineData("pipeline token canceled", "message", "Skipped")]
    [InlineData("pipeline token canceled", "sequence", "Skipped")]
    public async Task RollbackAsync_ShouldReportReleasedInsteadOfSkipped_WhenMessageIsConsumedAgain(
        string state,
        string kind,
        string expectedOutcome)
    {
        CumulativeChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            stoppingToken: new CancellationToken(state == "stopping"));
        ConsumerTransactionManager transaction = new(
            context,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(state == "pipeline token canceled"));
        EventsCounter counter = new(transaction);

        if (kind.EndsWith("sequence", StringComparison.Ordinal))
        {
            ISequence sequence = Substitute.For<ISequence>();
            sequence.AbortReason.Returns(kind == "sequence" ? SequenceAbortReason.Error : SequenceAbortReason.IncompleteSequence);
            context.SetSequence(sequence, true);
        }
        else if (kind.EndsWith("chunked message", StringComparison.Ordinal))
        {
            BufferedChunkedMessage chunkedMessage = new(new ChunkedMessageKey("test", "key"), 2, context, Substitute.For<ISilverbackLogger>());
            chunkedMessage.Add(new BufferedChunk(chunkedMessage, 0, [1]), context.Envelope.BrokerMessageIdentifier);
            context.ChunkedMessage = chunkedMessage;

            if (kind == "chunked message")
                chunkedMessage.Assemble();
        }

        switch (state)
        {
            case "stop requested":
                context.Incarnation.RequestStop();
                break;
            case "repositioned":
                context.Incarnation.NotifyRepositioned();
                break;
            case "revoked":
                context.Incarnation.NotifyPartitionTakenAway();
                break;
        }

        if (state is "repositioned" or "revoked" or "ending")
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        await transaction.RollbackAsync(null, commitConsumer: true);

        context.DeliveryTransaction.Outcome.ToString().ShouldBe(expectedOutcome);
        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await consumer.Received(expectedOutcome == "Skipped" ? 1 : 0)
            .CommitSkippedAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        consumer.Received(1).ResetFailedAttempts(context.Envelope.BrokerMessageIdentifier);
        counter.SkippingCount.ShouldBe(0);
    }

    // It's skipped before the reading is canceled, but it's consumed again anyway
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollbackAsync_ShouldReportReleased_WhenReadingIsNotCanceledYet(bool isRevoked)
    {
        CumulativeCommitConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>();
        await using SequenceStore store = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        ConsumerTransactionManager transaction = new(context, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        if (isRevoked)
            context.Incarnation.NotifyPartitionTakenAway();
        else
            context.Incarnation.NotifyRepositioned();

        await transaction.RollbackAsync(null, commitConsumer: true);

        context.DeliveryTransaction.Outcome.ShouldBe(DeliveryOutcome.Released);
        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    private static ConsumerPipelineContext CreateContextRefusingOutcomes(SequenceStore? sequenceStore = null)
    {
        RequestHandlingConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        SequenceStore store = sequenceStore ?? new SequenceStore(new SilverbackLoggerSubstitute<SequenceStore>());
        store.Incarnation = new ChannelIncarnation(consumer, CancellationToken.None, onResolved: _ => false);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, sequenceStore: store);
        context.Incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));

        return context;
    }

    private sealed class TestSequence : SequenceBase<IInboundEnvelope>
    {
        public TestSequence(ConsumerPipelineContext context)
            : base("test-sequence", context, enforceTimeout: false, trackIdentifiers: false)
        {
        }

        public Task CompleteFromTestAsync() => CompleteAsync();
    }

    private sealed class EventsCounter
    {
        public EventsCounter(ConsumerTransactionManager transaction)
        {
            transaction.Committing.AddHandler(_ =>
            {
                CommittingCount++;
                return ValueTask.CompletedTask;
            });
            transaction.Committed.AddHandler(_ =>
            {
                CommittedCount++;
                return ValueTask.CompletedTask;
            });
            transaction.Aborting.AddHandler(_ =>
            {
                AbortingCount++;
                return ValueTask.CompletedTask;
            });
            transaction.Aborted.AddHandler(_ =>
            {
                AbortedCount++;
                return ValueTask.CompletedTask;
            });
            transaction.Skipping.AddHandler(_ =>
            {
                SkippingCount++;
                return ValueTask.CompletedTask;
            });
        }

        public int CommittingCount { get; private set; }

        public int CommittedCount { get; private set; }

        public int AbortingCount { get; private set; }

        public int AbortedCount { get; private set; }

        public int SkippingCount { get; private set; }
    }
}
