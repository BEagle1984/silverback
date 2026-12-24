// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequenceReaderBaseTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task GetSequenceAsync_ShouldThrow_WhenSequenceIdIsNullOrEmpty(string? sequenceId)
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        TestSequenceReader reader = new(sequenceId);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);

        Exception exception = await Should.ThrowAsync<InvalidOperationException>(() => reader.GetSequenceAsync(context).AsTask());

        exception.Message.ShouldBe("Sequence identifier not found or invalid.");
        sequenceStore.ReceivedCalls().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("complete")]
    [InlineData("aborted")]
    public async Task GetSequenceAsync_ShouldStartNewSequenceOnlyOncePreviousOneIsAbortedAndProcessed(string previousSequenceState)
    {
        SequenceStore sequenceStore = new(new SilverbackLoggerSubstitute<SequenceStore>());
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);
        using ConsumerPipelineContext previousContext = ConsumerPipelineContextHelper.CreateSubstitute(sequenceStore: sequenceStore);
        TaskCompletionSource abortTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource abortStartedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingAwaitedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isPending = previousSequenceState == "pending";

        SubstitutableSequence previousSequence = Substitute.For<SubstitutableSequence>();
        previousSequence.SequenceId.Returns("previous");
        previousSequence.Context.Returns(previousContext);
        previousSequence.IsPending.Returns(_ => isPending);
        previousSequence.IsComplete.Returns(previousSequenceState == "complete");
        previousSequence.IsAborted.Returns(_ => previousSequenceState != "complete" && !isPending);
        previousSequence.AbortIfIncompleteAsync().Returns(async _ =>
        {
            abortStartedTaskCompletionSource.TrySetResult();
            await abortTaskCompletionSource.Task;
            isPending = false;
        });
        previousSequence.ProcessingCompletedTask.Returns(_ =>
        {
            processingAwaitedTaskCompletionSource.TrySetResult();
            return processingTaskCompletionSource.Task;
        });
        await sequenceStore.AddAsync<ISequence>(previousSequence);

        ISequence newSequence = Substitute.For<ISequence>();
        newSequence.SequenceId.Returns("new");
        TestSequenceReader reader = new("new", newSequence);

        Task<ISequence> getSequenceTask = reader.GetSequenceAsync(context).AsTask();

        // The sequence that is still pending, or being aborted, is aborted first
        if (previousSequenceState != "complete")
        {
            await abortStartedTaskCompletionSource.Task.WaitAsync(Timeout);
            sequenceStore.ShouldBe([previousSequence]);
            processingAwaitedTaskCompletionSource.Task.IsCompleted.ShouldBeFalse();
            abortTaskCompletionSource.SetResult();
        }

        // Its processing is awaited in any case, since it completes only once the sequence is committed or its error is handled
        await processingAwaitedTaskCompletionSource.Task.WaitAsync(Timeout);
        getSequenceTask.IsCompleted.ShouldBeFalse();
        sequenceStore.ShouldBe([previousSequence]);

        processingTaskCompletionSource.SetResult();

        (await getSequenceTask.WaitAsync(Timeout)).ShouldBe(newSequence);
        sequenceStore.ShouldBe([newSequence]);
        await previousSequence.Received(previousSequenceState == "complete" ? 0 : 1).AbortIfIncompleteAsync();
    }

    private sealed class TestSequenceReader : SequenceReaderBase
    {
        private readonly string? _sequenceId;

        private readonly ISequence? _newSequence;

        public TestSequenceReader(string? sequenceId, ISequence? newSequence = null)
        {
            _sequenceId = sequenceId;
            _newSequence = newSequence;
        }

        public override ValueTask<bool> CanHandleAsync(ConsumerPipelineContext context) => ValueTask.FromResult(true);

        protected override ValueTask<string> GetSequenceIdAsync(ConsumerPipelineContext context) => ValueTask.FromResult(_sequenceId!);

        protected override ValueTask<bool> IsNewSequenceAsync(string sequenceId, ConsumerPipelineContext context) =>
            ValueTask.FromResult(true);

        protected override ISequence CreateNewSequenceCore(string sequenceId, ConsumerPipelineContext context) =>
            _newSequence ?? throw new InvalidOperationException("Unexpected new sequence.");
    }
}
