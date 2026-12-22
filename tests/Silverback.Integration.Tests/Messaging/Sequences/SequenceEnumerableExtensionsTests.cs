// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequenceEnumerableExtensionsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AbortAllAsync_ShouldAbortPendingSequencesAsPartOfTheirIncarnation()
    {
        ISequence pendingSequence = CreateSequence(isPending: true);
        ISequence otherPendingSequence = CreateSequence(isPending: true);
        ISequence completedSequence = CreateSequence(isPending: false);
        Task<ChannelIncarnation?> abort = SetupAbort(pendingSequence, SequenceAbortReason.Disposing);
        Task<ChannelIncarnation?> otherAbort = SetupAbort(otherPendingSequence, SequenceAbortReason.Disposing);

        await new[] { pendingSequence, otherPendingSequence, completedSequence }
            .AbortAllAsync(SequenceAbortReason.Disposing)
            .AsTask()
            .WaitAsync(Timeout);

        (await abort.WaitAsync(Timeout)).ShouldBe(pendingSequence.Context.Incarnation);
        (await otherAbort.WaitAsync(Timeout)).ShouldBe(otherPendingSequence.Context.Incarnation);
        await completedSequence.DidNotReceive().AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>());
    }

    [Fact]
    public async Task AbortParentsOfPendingSequencesAsync_ShouldAbortParentAsPartOfItsIncarnation()
    {
        ISequence parentSequence = CreateSequence(isPending: true);
        ISequence childSequence = CreateSequence(isPending: true);
        childSequence.ParentSequence.Returns(parentSequence);
        Task<ChannelIncarnation?> abort = SetupAbort(parentSequence, SequenceAbortReason.ConsumerAborted);

        await new[] { parentSequence, childSequence }
            .AbortParentsOfPendingSequencesAsync(SequenceAbortReason.ConsumerAborted)
            .AsTask()
            .WaitAsync(Timeout);

        (await abort.WaitAsync(Timeout)).ShouldBe(parentSequence.Context.Incarnation);
        await childSequence.DidNotReceive().AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>());
    }

    private static ISequence CreateSequence(bool isPending)
    {
        // Created first, since it sets up other substitutes
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        ISequence sequence = Substitute.For<ISequence>();
        sequence.IsPending.Returns(isPending);
        sequence.ParentSequence.Returns((ISequence?)null);
        sequence.Context.Returns(context);

        return sequence;
    }

    // Returns the incarnation that the sequence is aborted by
    private static Task<ChannelIncarnation?> SetupAbort(ISequence sequence, SequenceAbortReason abortReason)
    {
        TaskCompletionSource<ChannelIncarnation?> abort = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sequence.AbortAsync(abortReason, Arg.Any<Exception?>()).Returns(_ =>
        {
            abort.TrySetResult(ChannelIncarnation.Current);

            return Task.CompletedTask;
        });

        return abort.Task;
    }
}
