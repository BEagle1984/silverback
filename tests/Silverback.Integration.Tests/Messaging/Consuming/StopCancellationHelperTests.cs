// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Consuming;

public class StopCancellationHelperTests
{
    public static TheoryData<Exception[], bool> WrappedExceptions() => new()
    {
        { [new TaskCanceledException()], true },
        { [new TaskCanceledException(), new OperationCanceledException()], true },
        { [new AggregateException(new TaskCanceledException()), new OperationCanceledException()], true },
        { [new TaskCanceledException(), new InvalidOperationException()], false },
        { [new AggregateException(new InvalidOperationException()), new OperationCanceledException()], false },
        { [], false }
    };

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void IsStopCancellation_ShouldRecognizeCancellation_WhenStoppingOrEnding(bool isStopping, bool isEnding, bool expected)
    {
        ChannelIncarnation incarnation = CreateIncarnation(isEnding);

        StopCancellationHelper.IsStopCancellation(new TaskCanceledException(), incarnation, new CancellationToken(isStopping))
            .ShouldBe(expected);
    }

    // The exceptions of the subscribers invoked in parallel and of the asynchronous event handlers are wrapped
    [Theory]
    [MemberData(nameof(WrappedExceptions))]
    public void IsStopCancellation_ShouldRecognizeWrappedCancellation_WhenNothingElseFailed(Exception[] innerExceptions, bool expected)
    {
        AggregateException exception = new(innerExceptions);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.AbortReason.Returns(SequenceAbortReason.ConsumerAborted);

        StopCancellationHelper.IsStopCancellation(exception, CreateIncarnation(true), CancellationToken.None).ShouldBe(expected);
        StopCancellationHelper.IsStopCancellation(exception, CreateIncarnation(false), new CancellationToken(true)).ShouldBe(expected);
        StopCancellationHelper.IsStopCancellation(exception, CreateIncarnation(false), CancellationToken.None).ShouldBeFalse();
        StopCancellationHelper.IsStopCancellation(exception, sequence).ShouldBe(expected);
    }

    [Fact]
    public void IsStopCancellation_ShouldReturnFalse_WhenProcessingFailsWhileStoppingAndEnding()
    {
        ChannelIncarnation incarnation = CreateIncarnation(true);

        StopCancellationHelper.IsStopCancellation(new InvalidOperationException(), incarnation, new CancellationToken(true)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(SequenceAbortReason.ConsumerAborted, true)]
    [InlineData(SequenceAbortReason.Error, false)]
    public void IsStopCancellation_ShouldCheckReasonOfAbortedSequence(SequenceAbortReason abortReason, bool expected)
    {
        ISequence sequence = Substitute.For<ISequence>();
        sequence.AbortReason.Returns(abortReason);

        StopCancellationHelper.IsStopCancellation(new OperationCanceledException(), sequence).ShouldBe(expected);
        StopCancellationHelper.IsStopCancellation(new InvalidOperationException(), sequence).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, SequenceAbortReason.ConsumerAborted)]
    [InlineData(false, SequenceAbortReason.Error)]
    public void GetSequenceAbortReason_ShouldReturnConsumerAborted_WhenCanceledWhileEnding(bool isEnding, SequenceAbortReason expected)
    {
        ChannelIncarnation incarnation = CreateIncarnation(isEnding);

        StopCancellationHelper.GetSequenceAbortReason(new OperationCanceledException(), incarnation, CancellationToken.None)
            .ShouldBe(expected);
        StopCancellationHelper.GetSequenceAbortReason(new InvalidOperationException(), incarnation, CancellationToken.None)
            .ShouldBe(SequenceAbortReason.Error);
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public async Task IsStopCancellation_ShouldIgnoreEnding_WhenContextIsCommitted(
        bool isStopping,
        bool isEnding,
        bool isCommitted,
        bool expected)
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transactionManager = new(
            transactionContext,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager);
        CancellationToken stoppingToken = new(isStopping);

        if (isEnding)
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        if (isCommitted)
            await transactionManager.CommitAsync();

        StopCancellationHelper.IsStopCancellation(new TaskCanceledException(), context, stoppingToken).ShouldBe(expected);
        StopCancellationHelper.IsStopCancellation(new InvalidOperationException(), context, stoppingToken).ShouldBeFalse();
        StopCancellationHelper.GetSequenceAbortReason(new TaskCanceledException(), context, stoppingToken)
            .ShouldBe(expected ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.Error);
    }

    // Once the messages are committed there is nothing left to roll back: the wrapped exception is a failure also while stopping
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    public async Task IsStopCancellation_ShouldIgnoreWrappedCancellation_WhenContextIsCommitted(
        bool isStopping,
        bool isEnding,
        bool isCommitted,
        bool expected)
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transactionManager = new(
            transactionContext,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager);
        AggregateException exception = new(new TaskCanceledException());

        if (isEnding)
            context.Incarnation.ReadCancellationToken = new CancellationToken(true);

        if (isCommitted)
            await transactionManager.CommitAsync();

        StopCancellationHelper.IsStopCancellation(exception, context, new CancellationToken(isStopping)).ShouldBe(expected);
    }

    private static ChannelIncarnation CreateIncarnation(bool isEnding)
    {
        ChannelIncarnation incarnation = new(RequestHandlingConsumer.CreateSubstitute());

        if (isEnding)
            incarnation.ReadCancellationToken = new CancellationToken(true);

        return incarnation;
    }
}
