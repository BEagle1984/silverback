// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Messaging.Subscribers;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences;

public class SequenceBaseTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task AbortAsync_ShouldAwaitPendingAbort_WhenAlreadyAborting()
    {
        TaskCompletionSource removeTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource removeCalledTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        sequenceStore.RemoveAsync(Arg.Any<ISequence>()).Returns(_ =>
        {
            removeCalledTaskCompletionSource.TrySetResult();
            return new ValueTask(removeTaskCompletionSource.Task);
        });
        using TestSequence sequence = CreateSequence(new HookLogger(), sequenceStore);

        Task firstAbortTask = sequence.AbortAsync(SequenceAbortReason.ConsumerAborted);
        await removeCalledTaskCompletionSource.Task.WaitAsync(Timeout);
        Task secondAbortTask = sequence.AbortAsync(SequenceAbortReason.ConsumerAborted);
        await Task.WhenAny(secondAbortTask, Task.Delay(100));
        bool isCompletedBeforeFirstAbort = secondAbortTask.IsCompleted;

        // Release the first abort before asserting, otherwise a failure would block the disposal forever
        removeTaskCompletionSource.SetResult();
        await Task.WhenAll(firstAbortTask, secondAbortTask).WaitAsync(Timeout);

        isCompletedBeforeFirstAbort.ShouldBeFalse();
        sequence.IsAborted.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task AbortIfIncompleteAsync_ShouldAwaitPendingAbort_WhenAlreadyAborting()
    {
        TaskCompletionSource removeTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource removeCalledTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        sequenceStore.RemoveAsync(Arg.Any<ISequence>()).Returns(_ =>
        {
            removeCalledTaskCompletionSource.TrySetResult();
            return new ValueTask(removeTaskCompletionSource.Task);
        });
        using TestSequence sequence = CreateSequence(new HookLogger(), sequenceStore);

        Task abortTask = sequence.AbortAsync(SequenceAbortReason.ConsumerAborted);
        await removeCalledTaskCompletionSource.Task.WaitAsync(Timeout);
        Task abortIfIncompleteTask = sequence.AbortIfIncompleteAsync();
        await Task.WhenAny(abortIfIncompleteTask, Task.Delay(100));
        bool isCompletedBeforeAbort = abortIfIncompleteTask.IsCompleted;

        // Release the abort before asserting, otherwise a failure would block the disposal forever
        removeTaskCompletionSource.SetResult();
        await Task.WhenAll(abortTask, abortIfIncompleteTask).WaitAsync(Timeout);

        isCompletedBeforeAbort.ShouldBeFalse();
        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task Dispose_ShouldNotBlock_WhenAbortFailed()
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        sequenceStore.RemoveAsync(Arg.Any<ISequence>()).Returns(ValueTask.FromException(new InvalidOperationException("test")));
        TestSequence sequence = CreateSequence(new HookLogger(), sequenceStore);

        await Should.ThrowAsync<InvalidOperationException>(() => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted));

        await Task.Run(sequence.Dispose).WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook and the tasks complete before the disposal")]
    public async Task AddAsync_ShouldNotDeadlock_WhenAbortedWhileCompletingSequence()
    {
        HookLogger logger = new();
        TestSequence sequence = CreateSequence(logger);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        using ManualResetEventSlim abortHoldsCompleteSemaphore = new();
        TaskCompletionSource addIsCompletingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Pause the AddAsync while it holds the add semaphore and is about to acquire the complete semaphore, until the
        // abort acquired the complete semaphore
        logger.OnLog(
            "{SequenceType} '{SequenceId}' is completing (total length {SequenceLength})...",
            () =>
            {
                addIsCompletingTaskCompletionSource.SetResult();
                abortHoldsCompleteSemaphore.Wait(Timeout);
            });

        _ = Task.Run(async () =>
        {
            await foreach (IInboundEnvelope dummy in stream)
            {
                // Just consume the stream
            }
        });
        Task<AddToSequenceResult> addTask = Task.Run(() => sequence.AddAsync(CreateEnvelope(), true));
        await addIsCompletingTaskCompletionSource.Task.WaitAsync(Timeout);

        logger.OnLog("Semaphore acquired", abortHoldsCompleteSemaphore.Set);
        Task abortTask = Task.Run(() => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted));

        await Task.WhenAll(addTask, abortTask).WaitAsync(Timeout);

        AddToSequenceResult addResult = await addTask;
        addResult.IsSuccess.ShouldBeTrue();
        sequence.IsAborted.ShouldBeTrue();

        // Dispose only if not deadlocked, otherwise it would block the test forever
        sequence.Dispose();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook completes before the disposal")]
    public async Task Dispose_ShouldAwaitAbort_WhenAbortAcquiresCompleteSemaphoreBeforeDispose()
    {
        HookLogger logger = new();
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        TestSequence sequence = CreateSequence(logger, sequenceStore);
        using ManualResetEventSlim disposeHoldsAddSemaphore = new();
        TaskCompletionSource abortHoldsCompleteSemaphoreTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Pause the abort while it holds the complete semaphore and before it starts aborting, until the dispose acquired the add
        // semaphore
        logger.OnLog(
            "Semaphore acquired",
            () =>
            {
                abortHoldsCompleteSemaphoreTaskCompletionSource.SetResult();
                disposeHoldsAddSemaphore.Wait(Timeout);
            });
        logger.OnLog("Dispose is waiting complete semaphore ({SequenceType} '{SequenceId}')...", disposeHoldsAddSemaphore.Set);

        Task abortTask = Task.Run(() => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted));
        await abortHoldsCompleteSemaphoreTaskCompletionSource.Task.WaitAsync(Timeout);
        Task disposeTask = Task.Run(sequence.Dispose);

        await Task.WhenAll(abortTask, disposeTask).WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
        await sequenceStore.Received(1).RemoveAsync(sequence);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hooks complete before the disposal")]
    public async Task Dispose_ShouldStopPendingAdd_WhenAddStartedBeforeDisposing()
    {
        HookLogger logger = new();
        TestSequence sequence = CreateSequence(logger);
        using ManualResetEventSlim disposeHoldsAddSemaphore = new();
        using ManualResetEventSlim addIsWaiting = new();
        Task? disposeTask = null;

        // Pause the dispose while it holds the add semaphore and before it stops the pending waits, until the add is waiting for the
        // add semaphore
        logger.OnLog(
            "Dispose is waiting complete semaphore ({SequenceType} '{SequenceId}')...",
            () =>
            {
                disposeHoldsAddSemaphore.Set();
                addIsWaiting.Wait(Timeout);
            });

        // Dispose after the add checked whether the sequence is disposed and before it waits for the add semaphore
        logger.OnLog(
            "Waiting for semaphore...",
            () =>
            {
                disposeTask = Task.Run(sequence.Dispose);
                disposeHoldsAddSemaphore.Wait(Timeout);
            });

        // AddAsync returns the pending task as soon as it is waiting for the add semaphore
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        bool isAddCompletedBeforeDisposeContinues = addTask.IsCompleted;
        addIsWaiting.Set();

        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);
        await disposeTask.ShouldNotBeNull().WaitAsync(Timeout);

        isAddCompletedBeforeDisposeContinues.ShouldBeFalse();
        addResult.ShouldBe(AddToSequenceResult.Failed);
        sequence.IsPending.ShouldBeTrue();
    }

    [Theory]
    [InlineData(nameof(ISequence.AbortAsync))]
    [InlineData(nameof(ISequence.AbortIfIncompleteAsync))]
    [InlineData(nameof(TestSequence.CompleteFromTestAsync))]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hooks complete before the disposal")]
    public async Task Dispose_ShouldStopPendingCompleteOrAbort_WhenStartedBeforeDisposing(string operation)
    {
        HookLogger logger = new();
        TestSequence sequence = CreateSequence(logger);
        Task disposeHoldsSemaphoresTask = ((TaskCompletionSource)typeof(SequenceBase<IInboundEnvelope>)
            .GetField("_disposeTaskCompletionSource", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(sequence)!).Task;
        Task? disposeTask = null;

        // The pending push holds the dispose completing the streams, after it acquired the semaphores and before it disposes them
        sequence.CreateStream<IInboundEnvelope>();
        using CancellationTokenSource pushCancellationTokenSource = new();
        Task pushTask = ((MessageStreamProvider<IInboundEnvelope>)sequence.StreamProvider)
            .PushAsync(CreateEnvelope(), cancellationToken: pushCancellationTokenSource.Token);

        // Dispose after the operation checked whether the sequence is disposed and before it waits for the complete semaphore
        logger.OnLog(
            "Waiting for semaphore...",
            () =>
            {
                disposeTask = Task.Run(sequence.Dispose);
                disposeHoldsSemaphoresTask.Wait(Timeout);
            });

        Task operationTask = operation switch
        {
            nameof(ISequence.AbortAsync) => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted),
            nameof(ISequence.AbortIfIncompleteAsync) => sequence.AbortIfIncompleteAsync(),
            nameof(TestSequence.CompleteFromTestAsync) => sequence.CompleteFromTestAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
        };
        await operationTask.WaitAsync(Timeout);
        bool isDisposedBeforeOperationCompleted = disposeTask.ShouldNotBeNull().IsCompleted;

        await pushCancellationTokenSource.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(pushTask.WaitAsync(Timeout));
        await disposeTask.ShouldNotBeNull().WaitAsync(Timeout);

        isDisposedBeforeOperationCompleted.ShouldBeFalse();

        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteAsync_ShouldAbort_WhenProcessingAlreadyCompleted()
    {
        TestSequence sequence = CreateSequence(new HookLogger());
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();
        sequence.Context.ProcessingTask = Task.CompletedTask;

        // Pull the message and stop enumerating: its push waits for the next pull, which never comes (and, being the first
        // message, nothing but the sequencer monitor is watching the processing task yet)
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.EnumerationAborted);
        sequence.IsCompleting.ShouldBeFalse();
        addResult.IsAborted.ShouldBeTrue();
        sequence.Dispose();
    }

    // E.g. the max wait time of a batch elapses while its subscriber, which might swallow the cancellation, is still handling it
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteAsync_ShouldRollBackInsteadOfCompleting_WhenIncarnationIsEndingOrStopIsRequested(bool isEnding)
    {
        TestSequence sequence = CreateSequence(new HookLogger());

        if (isEnding)
            sequence.Context.Incarnation.ReadCancellationToken = new CancellationToken(true);
        else
            sequence.Context.Incarnation.RequestStop();

        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);

        sequence.IsComplete.ShouldBeFalse();
        sequence.IsCompleting.ShouldBeFalse();
        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
        await sequence.Context.TransactionManager.Received(1).RollbackAsync(null, throwIfAlreadyCommitted: false, stopConsuming: false);
        await sequence.Context.TransactionManager.DidNotReceive().CommitAsync();
        sequence.Dispose();
    }

    // The subscriber might be done with a message (or have swallowed its cancellation) when the sequence is about to be completed
    [Theory]
    [InlineData("none", true)]
    [InlineData("reading stopped", true)]
    [InlineData("repositioned", false)]
    public async Task AddAsync_ShouldCompleteSequenceUnlessRepositioned_WhenLastMessageIsProcessed(string ending, bool shouldComplete)
    {
        using TestSequence sequence = CreateSequence(new HookLogger());
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        EndIncarnation(sequence, ending);
        ValueTask<bool> moveNextTask = enumerator.MoveNextAsync();
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);

        // Left pending, for it to be aborted with its incarnation, and therefore still being enumerated
        addResult.IsSuccess.ShouldBeTrue();
        sequence.IsComplete.ShouldBe(shouldComplete);
        sequence.IsPending.ShouldBe(!shouldComplete);
        sequence.IsCompleting.ShouldBeFalse();

        if (!shouldComplete)
            await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);

        Exception? exception = await Record.ExceptionAsync(() => moveNextTask.AsTask().WaitAsync(Timeout));

        if (shouldComplete)
            exception.ShouldBeNull();
        else
            exception.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    // E.g. the max wait time of a batch elapses while its subscriber is still processing a message, and only then the reading ends
    [Theory]
    [InlineData("none", true)]
    [InlineData("reading stopped", true)]
    [InlineData("repositioned", false)]
    public async Task CompleteAsync_ShouldCompleteSequenceUnlessRepositioned_WhenReadingEndsWhileWaitingForPendingMessage(
        string ending,
        bool shouldComplete)
    {
        using AbortTestSequence sequence = new(CreateContext(new HookLogger()));
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        Task completeTask = sequence.CompleteFromTestAsync();
        sequence.IsCompleting.ShouldBeTrue();
        completeTask.IsCompleted.ShouldBeFalse();

        EndIncarnation(sequence, ending);
        await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout);
        await completeTask.WaitAsync(Timeout);
        await addTask.WaitAsync(Timeout);

        sequence.IsComplete.ShouldBe(shouldComplete);
        sequence.IsPending.ShouldBe(!shouldComplete);
        sequence.IsCompleting.ShouldBeFalse();

        if (!shouldComplete)
            await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);
    }

    [Fact]
    public async Task CompleteAsync_ShouldNotSetCompleting_WhenAlreadyAborted()
    {
        TestSequence sequence = CreateSequence(new HookLogger());
        await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);

        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);

        sequence.IsCompleting.ShouldBeFalse();
        sequence.IsAborted.ShouldBeTrue();
        sequence.Dispose();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook completes before the disposal")]
    public async Task CompleteAsync_ShouldNotBlock_WhenProcessingCompletesWhileCompleting()
    {
        HookLogger logger = new();
        TestSequence sequence = CreateSequence(logger);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sequence.Context.ProcessingTask = processingTaskCompletionSource.Task;
        Task? earlyExitHandlingTask = null;

        // Pull the message and stop enumerating: its push waits for the next pull, which never comes
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        // Complete the processing while the completion is starting and handle the early exit as the TransactionHandlerConsumerBehavior
        // does: abort unless completing, otherwise commit and dispose (which cancels the pending push)
        logger.OnLog(
            "Completing {SequenceType} '{SequenceId}' (length {SequenceLength})...",
            () =>
            {
                processingTaskCompletionSource.SetResult();

                earlyExitHandlingTask = sequence.IsCompleting || sequence.IsComplete
                    ? Task.Run(
                        () =>
                        {
                            ((ISequenceImplementation)sequence).NotifyProcessingCompleted();
                            sequence.Dispose();
                        })
                    : Task.Run(() => sequence.AbortAsync(SequenceAbortReason.EnumerationAborted));
            });

        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
        await earlyExitHandlingTask.ShouldNotBeNull().WaitAsync(Timeout);
        await addTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task AddAsync_ShouldCompleteSequence_WhenLastMessageIsAddedAfterProcessingCompleted()
    {
        // The processing completes while the last message is being added
        TestSequence sequence = CreateSequence(new HookLogger());
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        sequence.Context.ProcessingTask = Task.CompletedTask;

        Task<int> enumerationTask = Task.Run(async () =>
        {
            int count = 0;

            await foreach (IInboundEnvelope dummy in stream)
            {
                count++;
            }

            return count;
        });
        AddToSequenceResult addResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);

        int enumeratedCount = await enumerationTask.WaitAsync(Timeout);

        addResult.IsSuccess.ShouldBeTrue();
        sequence.IsComplete.ShouldBeTrue();
        enumeratedCount.ShouldBe(1);
        sequence.Dispose();
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task AddAsync_ShouldTrackMessageBeingProcessedWhenAborted_WhenPulledAndCommitIsCumulative(
        bool isCommitCumulative,
        bool isPulled,
        bool expectedIsTracked)
    {
        IConsumer consumer = isCommitCumulative ? Substitute.For<CumulativeCommitConsumer>() : Substitute.For<IConsumer>();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        using AbortTestSequence sequence = new(context, true);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();
        InboundEnvelope envelope = CreateEnvelope();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);

        if (isPulled)
            (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);
        await addTask.WaitAsync(Timeout);

        sequence.GetCommitIdentifiers().ShouldBe(expectedIsTracked ? [envelope.BrokerMessageIdentifier] : []);
    }

    [Fact]
    public async Task AddAsync_ShouldNotTrackMessageBeingProcessedWhenAborted_WhenIdentifiersAreNotTracked()
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: Substitute.For<CumulativeCommitConsumer>());
        using AbortTestSequence sequence = new(context);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);
        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        result.IsAborted.ShouldBeTrue();
        sequence.GetCommitIdentifiers().ShouldBeEmpty();
    }

    [Fact]
    public async Task IsLastPulled_ShouldReturnFalse_WhenAbortedBeforeMessageIsLastPulled()
    {
        TestSequence sequence = CreateSequence(new HookLogger());
        sequence.CreateStream<IInboundEnvelope>();
        InboundEnvelope envelope = CreateEnvelope();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);

        addResult.IsAborted.ShouldBeTrue();
        sequence.IsLastPulled(envelope).ShouldBeFalse();
        sequence.Dispose();
    }

    [Fact]
    public async Task IsLastPulled_ShouldReturnTrue_WhenAbortedAfterMessageIsLastPulled()
    {
        TestSequence sequence = CreateSequence(new HookLogger());
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();
        InboundEnvelope envelope = CreateEnvelope();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);

        addResult.IsAborted.ShouldBeTrue();
        sequence.IsLastPulled(envelope).ShouldBeTrue();
        sequence.IsLastPulled(CreateEnvelope()).ShouldBeFalse();
        sequence.Dispose();
    }

    [Fact]
    public async Task IsLastPulled_ShouldReturnFalse_WhenAddedToAbortedSequence()
    {
        TestSequence sequence = CreateSequence(new HookLogger());
        sequence.CreateStream<IInboundEnvelope>();
        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        InboundEnvelope envelope = CreateEnvelope();

        AddToSequenceResult addResult = await sequence.AddAsync(envelope, true).WaitAsync(Timeout);

        addResult.IsAborted.ShouldBeTrue();
        sequence.IsLastPulled(envelope).ShouldBeFalse();
        sequence.Dispose();
    }

    [Theory]
    [InlineData("committing handler failed", true)]
    [InlineData("consumer commit failed", true)]
    [InlineData("committed handler failed", false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task AbortAsync_ShouldRollBackAndStopConsumer_WhenCommitFailsAfterEnumerationAbortedAndErrorIsNotHandled(
        string scenario,
        bool shouldRollBack)
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transactionManager = new(transactionContext, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        List<string> transactionEvents = TrackTransactionEvents(transactionManager);

        switch (scenario)
        {
            case "committing handler failed":
                transactionManager.Committing.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
                break;
            case "consumer commit failed":
                transactionContext.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
                    .Returns(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
                break;
            default:
                transactionManager.Committed.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
                break;
        }

        using TestSequence sequence = new(ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager));

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        // The failed commit is handled like the failure of the sequence, applying the error policies (the default stop policy doesn't
        // handle it). The commit exception is notified, and therefore rethrown to the reader awaiting the sequence, while the transaction
        // is rolled back without committing the consumer and the consumer is stopped. The transaction committed to the consumer can't be
        // rolled back anymore: the consumer is just stopped.
        Exception? exception = await Record.ExceptionAsync(() => sequence.ProcessingCompletedTask.WaitAsync(Timeout));
        exception.ShouldNotBeNull();
        (exception.InnerException ?? exception).Message.ShouldBe("Commit failed.");
        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        sequence.AbortException.ShouldBe(exception);
        transactionEvents.ShouldBe(shouldRollBack ? ["Aborting", "Aborted"] : []);
        transactionManager.IsConsumerRolledBack.ShouldBe(shouldRollBack);
        transactionContext.Consumer.ShouldHaveReceivedStopRequest(transactionContext.Envelope.BrokerMessageIdentifier);
        await transactionContext.Consumer.Received(shouldRollBack ? 1 : 0)
            .RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task AbortAsync_ShouldRollBackInsteadOfCommitting_WhenEnumerationIsAbortedWhileStoppingOrRepositioned(
        bool isStopRequested,
        bool isStopping,
        bool isRepositioned)
    {
        bool shouldRollBack = isStopRequested || isStopping || isRepositioned;
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker());
        InboundEnvelope envelope = CreateEnvelope();
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();

        // Canceled as soon as the stop is requested, unlike the token of the subscribers
        RequestHandlingConsumer consumer = Substitute.For<RequestHandlingConsumer>();
        consumer.ProcessingToken.Returns(new CancellationToken(isStopRequested));
        ConsumerPipelineContext context = new(envelope, consumer, Substitute.For<ISequenceStore>(), [], serviceProvider)
        {
            TransactionManager = transactionManager,
            StoppingToken = new CancellationToken(isStopping)
        };
        using TestSequence sequence = new(context);

        if (isRepositioned)
            context.Incarnation.NotifyRepositioned();

        // The subscriber returned, possibly just because its token was canceled or because it stopped the consumer
        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(shouldRollBack ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.EnumerationAborted);
        await transactionManager.Received(shouldRollBack ? 0 : 1).CommitAsync();
        await transactionManager.ReceivedWithAnyArgs(shouldRollBack ? 1 : 0).RollbackAsync(null);
    }

    // With MQTT the messages are acknowledged on their own, and the subscriber is done with them
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task AbortAsync_ShouldRollBackInsteadOfCommitting_WhenEnumerationIsAbortedWhileEndingAndCommitIsCumulative(
        bool isCommitCumulative,
        bool isEnding,
        bool shouldRollBack)
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            transactionManager: transactionManager);
        using TestSequence sequence = new(context);
        context.Incarnation.ReadCancellationToken = new CancellationToken(isEnding);

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(shouldRollBack ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.EnumerationAborted);
        await transactionManager.Received(shouldRollBack ? 0 : 1).CommitAsync();
        await transactionManager.ReceivedWithAnyArgs(shouldRollBack ? 1 : 0).RollbackAsync(null);
    }

    // The sequence left pending because of the repositioning is found incomplete by the next message, before the reader is canceled
    [Theory]
    [InlineData("none", true)]
    [InlineData("reading stopped", true)]
    [InlineData("repositioned", false)]
    public async Task AbortAsync_ShouldNotCommitOffsetsOfIncompleteSequence_WhenRepositioned(string ending, bool isCommitted)
    {
        ConsumerPipelineContext context = CreateContext(new HookLogger());
        using TestSequence sequence = new(context);
        EndIncarnation(sequence, ending);

        await sequence.AbortAsync(SequenceAbortReason.IncompleteSequence).WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(isCommitted ? SequenceAbortReason.IncompleteSequence : SequenceAbortReason.ConsumerAborted);
        await context.TransactionManager.ReceivedWithAnyArgs(1).RollbackAsync(null);
        await context.TransactionManager.Received(isCommitted ? 1 : 0).RollbackAsync(null, true);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("skip")]
    public async Task AbortAsync_ShouldApplyErrorPolicies_WhenCommitFailsAfterEnumerationAborted(string policy)
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();
        ConsumerTransactionManager transactionManager = new(transactionContext, Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        List<string> transactionEvents = TrackTransactionEvents(transactionManager);
        transactionManager.Committing.AddHandler(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
        HookLogger logger = new();
        bool isErrorLogged = false;
        logger.OnLog("Error occurred processing {SequenceType} {SequenceId} | Length: {SequenceLength}", () => isErrorLogged = true);
        IErrorPolicy errorPolicy = policy == "retry" ? new RetryErrorPolicy() : new SkipMessageErrorPolicy();
        using TestSequence sequence = new(CreateErrorPolicyContext(logger, errorPolicy, transactionManager));

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        // The failed commit is handled like the failure of the sequence, applying the error policies and logging the error
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        Exception abortException = sequence.AbortException.ShouldNotBeNull();
        (abortException.InnerException ?? abortException).Message.ShouldBe("Commit failed.");
        isErrorLogged.ShouldBeTrue();
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        transactionManager.IsConsumerRolledBack.ShouldBe(policy == "retry");
        await transactionContext.Consumer.Received(policy == "retry" ? 1 : 0)
            .RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await transactionContext.Consumer.Received(policy == "skip" ? 1 : 0)
            .CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        transactionContext.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task AbortAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenCommitIsCanceledByConsumerStopAfterEnumerationAborted(
        bool isConsumerStopping)
    {
        using ConsumerPipelineContext transactionContext = ConsumerPipelineContextHelper.CreateSubstitute();

        // The token passed to the consumer pipeline is canceled when the consumer is stopping
        ConsumerTransactionManager transactionManager = new(
            transactionContext,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>(),
            new CancellationToken(isConsumerStopping));
        List<string> transactionEvents = TrackTransactionEvents(transactionManager);

        // The consumer commit throws an OperationCanceledException, which reaches the commit caller unwrapped (unlike the exceptions
        // thrown by the Committing and Committed handlers, which are wrapped in an AggregateException)
        transactionContext.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromException(new OperationCanceledException("Commit canceled.")));

        HookLogger logger = new();
        bool isErrorLogged = false;
        logger.OnLog("Error occurred processing {SequenceType} {SequenceId} | Length: {SequenceLength}", () => isErrorLogged = true);
        using TestSequence sequence = new(CreateErrorPolicyContext(logger, new RetryErrorPolicy(), transactionManager));

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        // The cancellation requested by the consumer stop isn't a failure, as when the commit of a completed sequence is canceled (see
        // StopCancellationHelper.GetSequenceAbortReason): the sequence is rolled back as when the consumer aborts it, without applying
        // the error policies, logging the error or stopping the consumer. Any other cancellation is handled by the error policies, which
        // retry the sequence.
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        sequence.AbortReason.ShouldBe(isConsumerStopping ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.Error);
        sequence.AbortException.ShouldBeOfType<OperationCanceledException>();
        isErrorLogged.ShouldBe(!isConsumerStopping);
        sequence.Context.Consumer.Received(isConsumerStopping ? 0 : 1).IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        transactionManager.IsConsumerRolledBack.ShouldBeTrue();
        await transactionContext.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        transactionContext.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("enumeration-aborted")]
    public async Task AddAsync_ShouldFailWithoutAborting_WhenRefusedByTimeoutAndSequenceIsCommittedOnAbort(string abort)
    {
        AddToSequenceResult result = await AddRefusedByTimeoutAsync(abort);

        // The message didn't join the committed sequence: the sequencer adds it to a new sequence, unless stopping (see AbortTask)
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("incomplete")]
    [InlineData("consumer-aborted")]
    [InlineData("disposing")]
    public async Task AddAsync_ShouldReturnAborted_WhenRefusedByTimeoutAndSequenceIsNotCommittedOnAbort(string abort)
    {
        AddToSequenceResult result = await AddRefusedByTimeoutAsync(abort);

        // The message is consumed again after the rollback (or the restart), or discarded with the incomplete sequence
        result.IsAborted.ShouldBeTrue();
    }

    [Theory]
    [InlineData("skip", false)]
    [InlineData("enumeration-aborted", false)]
    [InlineData("skip", true)]
    public async Task AddAsync_ShouldFailWithoutAborting_WhenAbortedAfterBeingFoundAndCommittedOnAbort(string abort, bool isDisposed)
    {
        AddToSequenceResult result = await AddToSequenceAbortedAfterBeingFoundAsync(abort, isDisposed);

        // The message isn't committed with the sequence (and then with the next message without being processed): the sequencer adds it
        // to a new sequence, unless stopping (see AbortTask)
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("incomplete")]
    [InlineData("consumer-aborted")]
    [InlineData("disposing")]
    public async Task AddAsync_ShouldReturnAborted_WhenAbortedAfterBeingFoundAndNotCommittedOnAbort(string abort)
    {
        AddToSequenceResult result = await AddToSequenceAbortedAfterBeingFoundAsync(abort, false);

        // The message is consumed again after the rollback (or the restart), or discarded with the incomplete sequence
        result.IsAborted.ShouldBeTrue();
    }

    [Theory]
    [InlineData("skip", false)]
    [InlineData("enumeration-aborted", false)]
    [InlineData("skip", true)]
    public async Task AddAsync_ShouldReturnAborted_WhenSequenceStartedByMessageIsAbortedAndCommittedOnAbort(string abort, bool isDisposed)
    {
        AddToSequenceResult result = await AddToSequenceAbortedAfterBeingFoundAsync(abort, isDisposed, isFound: false);

        // The sequence shares the context of the message that started it, which can't be reused for a new sequence: the message shares
        // the outcome of the sequence instead (e.g. skipped or ignored with it)
        result.IsAborted.ShouldBeTrue();
    }

    [Theory]
    [InlineData("enumeration-aborted", true)]
    [InlineData("consumer-aborted", true)]
    [InlineData("enumeration-aborted", false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseMessage_WhenAbortedRightBeforePush(string abort, bool isFound)
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));

        // Found in the store by the reader, otherwise it's the new sequence started by the added message
        if (isFound)
            ((ISequenceImplementation)sequence).SetIsNew(false);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Just consume the stream
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();

        // Aborted after the checks at the beginning of the add, right before the push
        Task? abortTask = null;
        sequence.OnNextAdd(() => abortTask = sequence.AbortAsync(
            abort == "enumeration-aborted" ? SequenceAbortReason.EnumerationAborted : SequenceAbortReason.ConsumerAborted));

        AddToSequenceResult result = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        (abortTask != null).ShouldBeTrue();
        await abortTask!.WaitAsync(Timeout);

        // The message didn't join the sequence (instead of failing the processing). The message that started the sequence shares its
        // outcome instead of being added to the next one.
        sequence.Length.ShouldBe(1);

        if (abort == "enumeration-aborted" && isFound)
        {
            result.IsSuccess.ShouldBeFalse();
            result.IsAborted.ShouldBeFalse();
            (result.AbortTask?.IsCompleted).ShouldBe(true);
        }
        else
        {
            result.IsAborted.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseMessage_WhenStreamIsCompletedWhilePushing(bool isFound)
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));

        // Found in the store by the reader, otherwise it's the new sequence started by the added message
        if (isFound)
            ((ISequenceImplementation)sequence).SetIsNew(false);

        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Just consume the stream
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();

        // The sequence is being completed (e.g. by the max wait time) and its stream is completed right before the push, which is therefore
        // canceled before the streams provider is marked as completed
        sequence.OnNextAdd(() =>
        {
            typeof(SequenceBase<IInboundEnvelope>)
                .GetField("_isCompleting", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sequence, true);
            _ = ((IMessageStreamEnumerable)stream).CompleteAsync();
        });

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        ((ISequenceImplementation)sequence).NotifyProcessingCompleted();
        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        // The message is added to the next sequence (or shares the outcome of the sequence it started, never retried on its context)
        result.IsSuccess.ShouldBe(!isFound);
        result.IsAborted.ShouldBe(!isFound);
        sequence.Length.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseMessage_WhenPushIsCanceledByCompletionAndSequenceIsThenSkipped()
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));
        ((ISequenceImplementation)sequence).SetIsNew(false);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Just consume the stream
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();

        // The sequence is being completed (e.g. by the max wait time) and its stream completed, so that the push is canceled
        sequence.OnNextAdd(() =>
        {
            typeof(SequenceBase<IInboundEnvelope>)
                .GetField("_isCompleting", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sequence, true);
            _ = ((IMessageStreamEnumerable)stream).CompleteAsync();
        });

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);

        // The sequence then fails and is skipped
        await sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test")).WaitAsync(Timeout);
        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        // The message didn't join the sequence: it's added to the next one, instead of being skipped (and committed) with it
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
        sequence.Length.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldRefuseMessage_WhenEnumerationIsAbortedBeforeMessageIsPulled()
    {
        using AbortTestSequence sequence = new(
            CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()),
            trackIdentifiers: true);
        ((ISequenceImplementation)sequence).SetIsNew(false);
        InboundEnvelope firstEnvelope = CreateEnvelope();

        AddToSequenceResult result = await AddUnpulledMessageToSequenceAbortedByEnumerationAsync(sequence, firstEnvelope);

        // The message isn't committed with the sequence without being processed, but added to the next sequence
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
        sequence.GetCommitIdentifiers().ShouldBe([firstEnvelope.BrokerMessageIdentifier]);
    }

    [Fact]
    public async Task AddAsync_ShouldRefuseMessage_WhenEnumerationIsAbortedBeforeMessageIsPulledWithCustomTransactionManager()
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        using AbortTestSequence sequence = new(
            CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy(), transactionManager),
            trackIdentifiers: true);
        ((ISequenceImplementation)sequence).SetIsNew(false);

        AddToSequenceResult result = await AddUnpulledMessageToSequenceAbortedByEnumerationAsync(sequence, CreateEnvelope());

        // The sequence is committed without the message, which is added to the next sequence
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
        await transactionManager.Received(1).CommitAsync();
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("skipped")]
    [InlineData("retried")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The subscriber task is awaited before the disposal")]
    public async Task AddAsync_ShouldRefuseMessage_WhenSequenceIsCompletedAfterEnumerationIsAbortedBeforeMessageIsPulled(string outcome)
    {
        IErrorPolicy errorPolicy = outcome == "retried" ? new RetryErrorPolicy { MaxFailedAttempts = 2 } : new SkipMessageErrorPolicy();
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), errorPolicy), trackIdentifiers: true);
        ((ISequenceImplementation)sequence).SetIsNew(false);
        InboundEnvelope secondEnvelope = CreateEnvelope();
        TaskCompletionSource secondMessagePushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>(
        [
            new DelegateMessageFilter(message =>
            {
                if (ReferenceEquals(message, secondEnvelope))
                    secondMessagePushed.TrySetResult();

                return true;
            })
        ]);
        TaskCompletionSource firstMessagePulled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource subscriberCancellationTokenSource = new();

        // The subscriber stops enumerating while waiting for the next message (e.g. canceled by its own token)
        Task subscriberTask = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream.WithCancellation(subscriberCancellationTokenSource.Token))
                {
                    firstMessagePulled.TrySetResult();
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped enumerating
            }
        });

        InboundEnvelope firstEnvelope = CreateEnvelope();
        AddToSequenceResult firstResult = await sequence.AddAsync(firstEnvelope, true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();
        await firstMessagePulled.Task.WaitAsync(Timeout);
        await subscriberCancellationTokenSource.CancelAsync();
        await subscriberTask.WaitAsync(Timeout);

        // The next message is pushed, but nobody pulls it. The subscriber returned (abandoning the stream, see SubscribedMethodInvoker)
        // and the sequence is completed (e.g. by the max wait time) before the early exit handling aborts it, acknowledging the push.
        // The completion waits for the message being delivered to the stream, which the filter signals.
        Task<AddToSequenceResult> addTask = sequence.AddAsync(secondEnvelope, true);
        await secondMessagePushed.Task.WaitAsync(Timeout);
        ((MessageStreamEnumerable<IInboundEnvelope>)stream).Abandon();
        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
        sequence.IsComplete.ShouldBeTrue();

        // Then the sequence is committed or, if the subscriber failed (rethrowing the cancellation), skipped or rolled back
        if (outcome == "completed")
            ((ISequenceImplementation)sequence).NotifyProcessingCompleted();
        else
            await sequence.AbortAsync(SequenceAbortReason.Error, new OperationCanceledException("test")).WaitAsync(Timeout);

        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        // The message isn't committed (or skipped) with the sequence without being processed, but added to the next sequence, unless the
        // sequence is rolled back, consuming the message again (an aborted result counts as handled, see AddToSequenceResult.Aborted)
        result.IsSuccess.ShouldBe(outcome == "retried");
        result.IsAborted.ShouldBe(outcome == "retried");
        sequence.Length.ShouldBe(1);
        sequence.GetCommitIdentifiers().ShouldBe([firstEnvelope.BrokerMessageIdentifier]);
    }

    [Fact]
    public async Task AddAsync_ShouldReturnAborted_WhenStreamsAreAbortedBeforeSequenceWhilePushing()
    {
        HookLogger logger = new();
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(logger, new SkipMessageErrorPolicy()));
        ((ISequenceImplementation)sequence).SetIsNew(false);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TaskCompletionSource secondMessagePulled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSubscriber = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            int count = 0;

            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Hold the second message without pulling the next one, so that its push stays pending
                    if (++count == 2)
                    {
                        secondMessagePulled.TrySetResult();
                        await releaseSubscriber.Task;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        try
        {
            AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
            firstResult.IsSuccess.ShouldBeTrue();

            Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
            await secondMessagePulled.Task.WaitAsync(Timeout);

            // Another subscriber failed: the publisher aborts the streams first, and the sequence only once the subscribers returned
            TaskCompletionSource addCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            logger.OnLog(
                "Operation canceled, skipping add to {SequenceType} '{SequenceId}' and waiting until it is completed.",
                addCanceled.SetResult);
            ((MessageStreamProvider)sequence.StreamProvider).AbortIfPending();
            await addCanceled.Task.WaitAsync(Timeout);
            sequence.IsPending.ShouldBeTrue();
            await sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test")).WaitAsync(Timeout);
            AddToSequenceResult result = await addTask.WaitAsync(Timeout);

            // The message (possibly processed by the healthy subscriber) shares the outcome of the abort
            result.IsAborted.ShouldBeTrue();
        }
        finally
        {
            releaseSubscriber.TrySetResult();
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseMessage_WhenStreamsAreAbortedBeforeSequenceBeforePush()
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));
        ((ISequenceImplementation)sequence).SetIsNew(false);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Just consume the stream
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();

        // Another subscriber failed right before the push: the publisher aborts the streams first, and the sequence only once the
        // subscribers returned
        sequence.OnNextAdd(() => ((MessageStreamProvider)sequence.StreamProvider).AbortIfPending());

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        sequence.IsPending.ShouldBeTrue();
        await sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test")).WaitAsync(Timeout);
        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        // The message didn't join the skipped sequence and is added to the next one, instead of failing the processing
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
        sequence.Length.ShouldBe(1);
    }

    [Theory]
    [InlineData(true, SequenceAbortReason.EnumerationAborted)]
    [InlineData(true, SequenceAbortReason.Error)]
    [InlineData(false, SequenceAbortReason.EnumerationAborted)]
    [InlineData(false, SequenceAbortReason.Error)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldReturnAborted_WhenAbortedBeforePushAndMessageIsNotAddedToNextSequence(
        bool isSequenceAborted,
        SequenceAbortReason reason)
    {
        using AbortTestSequence sequence = new(
            CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()),
            trackIdentifiers: true,
            isRefusedMessageAddedToNextSequence: false);
        InboundEnvelope envelope = CreateEnvelope();
        Exception? exception = reason == SequenceAbortReason.Error ? new InvalidOperationException("test") : null;
        Task abortTask = Task.CompletedTask;

        // The subscribers return or fail without reading the sequence, right before its first message is pushed. The publisher might
        // abort the streams before the sequence.
        sequence.OnNextAdd(() =>
        {
            if (isSequenceAborted)
                abortTask = sequence.AbortAsync(reason, exception);
            else
                ((MessageStreamProvider)sequence.StreamProvider).AbortIfPending();
        });

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);

        if (!isSequenceAborted)
            abortTask = sequence.AbortAsync(reason, exception);

        AddToSequenceResult result = await addTask.WaitAsync(Timeout);
        await abortTask.WaitAsync(Timeout);

        result.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(reason);
        sequence.Length.ShouldBe(0);
    }

    [Fact]
    public async Task AddAsync_ShouldSkipFilteredMessage()
    {
        using TrackingTestSequence sequence = new(CreateContext(new HookLogger()), 2);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        Task<List<IInboundEnvelope>> enumerationTask = Task.Run(async () =>
        {
            List<IInboundEnvelope> envelopes = [];

            await foreach (IInboundEnvelope envelope in stream)
            {
                envelopes.Add(envelope);
            }

            return envelopes;
        });
        InboundEnvelope<TestEventOne> filteredEnvelope = CreateInboundEnvelope(true);
        InboundEnvelope<TestEventOne> envelope1 = CreateInboundEnvelope();
        InboundEnvelope<TestEventOne> envelope2 = CreateInboundEnvelope();

        AddToSequenceResult filteredResult = await sequence.AddAsync(filteredEnvelope, true).WaitAsync(Timeout);

        // Not pushed, counted or tracked, like a message that no stream accepts
        filteredResult.IsSuccess.ShouldBeTrue();
        filteredResult.PushedStreamsCount.ShouldBe(0);
        sequence.Length.ShouldBe(0);
        sequence.GetCommitIdentifiers().ShouldBeEmpty();

        await sequence.AddAsync(envelope1, true).WaitAsync(Timeout);
        await sequence.AddAsync(envelope2, true).WaitAsync(Timeout);
        List<IInboundEnvelope> enumeratedEnvelopes = await enumerationTask.WaitAsync(Timeout);

        sequence.IsComplete.ShouldBeTrue();
        sequence.Length.ShouldBe(2);
        enumeratedEnvelopes.ShouldBe([envelope1, envelope2]);
        sequence.GetCommitIdentifiers().ShouldBe([envelope1.BrokerMessageIdentifier, envelope2.BrokerMessageIdentifier], true);
    }

    // A commit running at the same time could otherwise cover the message before it shares the outcome of the sequence
    [Theory]
    [InlineData("pushed")]
    [InlineData("enumeration aborted")]
    [InlineData("failed")]
    public async Task AddAsync_ShouldJoinTransactionBeforeTrackingMessage(string scenario)
    {
        IBrokerMessageIdentifiersTracker tracker = Substitute.For<IBrokerMessageIdentifiersTracker>();
        IBrokerMessageIdentifiersTrackerFactory trackerFactory = Substitute.For<IBrokerMessageIdentifiersTrackerFactory>();
        trackerFactory.GetTracker(Arg.Any<EndpointConfiguration>(), Arg.Any<IServiceProvider>()).Returns(tracker);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: Substitute.For<CumulativeCommitConsumer>(),
            serviceProvider: ServiceProviderHelper.GetScopedServiceProvider(services =>
            {
                services.AddFakeLogger().AddSilverback().WithConnectionToMessageBroker();
                services.AddSingleton(trackerFactory);
            }));
        InboundEnvelope envelope = CreateEnvelope();
        context.Incarnation.Ledger.Add(new BrokerMessage(envelope.BrokerMessageIdentifier));
        List<bool> joinedWhenTracked = [];
        tracker.When(substitute => substitute.TrackIdentifier(envelope.BrokerMessageIdentifier))
            .Do(_ => joinedWhenTracked.Add(context.DeliveryTransaction.Deliveries.Count == 1));
        using AbortTestSequence sequence = new(context, true);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool>? nextTask = null;

        if (scenario == "pushed")
        {
            nextTask = enumerator.MoveNextAsync().AsTask();
        }
        else
        {
            await sequence.AbortAsync(
                    scenario == "failed" ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.EnumerationAborted)
                .WaitAsync(Timeout);
        }

        await addTask.WaitAsync(Timeout);

        joinedWhenTracked.ShouldBe([true]);

        if (nextTask != null)
        {
            await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
            await nextTask.WaitAsync(Timeout);
        }
    }

    // The subscriber can return, and the sequence be committed, before the message that it received last is added
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddAsync_ShouldCommitMessage_WhenSequenceIsAlreadyCommitted(bool isCommitted)
    {
        CumulativeCommitConsumer consumer = Substitute.For<CumulativeCommitConsumer>();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer);
        using TestSequence sequence = new(context);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        InboundEnvelope envelope = CreateEnvelope();
        context.Incarnation.Ledger.Add(new BrokerMessage(envelope.BrokerMessageIdentifier));
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        if (isCommitted)
            context.ReportOutcome(DeliveryOutcome.Committed);

        Task<bool> nextTask = enumerator.MoveNextAsync().AsTask();
        (await addTask.WaitAsync(Timeout)).IsSuccess.ShouldBeTrue();

        await ((IConsumerRequestHandler)consumer).Received(isCommitted ? 1 : 0).CommitSkippedAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(
                identifiers => identifiers.Single() == envelope.BrokerMessageIdentifier));

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        await Should.NotThrowAsync(async () => await Task.WhenAny(nextTask).WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AddAsync_ShouldJoinTransactionOnlyIfSharingOutcome_WhenIdentifiersAreNotTracked(bool isUnbounded, bool isJoined)
    {
        ConsumerPipelineContext context = CreateContext(new HookLogger());
        using SequenceBase<IInboundEnvelope> sequence = isUnbounded
            ? new UnboundedSequence("unbounded|test", context)
            : new TestSequence(context);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        InboundEnvelope envelope = CreateEnvelope();
        context.Incarnation.Ledger.Add(new BrokerMessage(envelope.BrokerMessageIdentifier));
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> nextTask = enumerator.MoveNextAsync().AsTask();
        await addTask.WaitAsync(Timeout);

        context.Incarnation.Ledger.GetUnresolved(new DeliveryTransaction(), envelope.BrokerMessageIdentifier).Count.ShouldBe(isJoined ? 0 : 1);

        // Both the completed sequence and the unbounded one
        context.DeliveryTransaction.IsWaitingForInput.ShouldBeFalse();

        if (isUnbounded)
            await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        await Should.NotThrowAsync(async () => await Task.WhenAny(nextTask).WaitAsync(Timeout));
    }

    [Fact]
    public async Task AddAsync_ShouldWaitForInput_UntilLastMessageIsAdded()
    {
        IBrokerMessageIdentifiersTracker tracker = Substitute.For<IBrokerMessageIdentifiersTracker>();
        IBrokerMessageIdentifiersTrackerFactory trackerFactory = Substitute.For<IBrokerMessageIdentifiersTrackerFactory>();
        trackerFactory.GetTracker(Arg.Any<EndpointConfiguration>(), Arg.Any<IServiceProvider>()).Returns(tracker);
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: ServiceProviderHelper.GetScopedServiceProvider(services =>
            {
                services.AddFakeLogger().AddSilverback().WithConnectionToMessageBroker();
                services.AddSingleton(trackerFactory);
            }));
        InboundEnvelope firstEnvelope = CreateEnvelope();
        InboundEnvelope lastEnvelope = CreateEnvelope();
        DeliveryLedger ledger = context.Incarnation.Ledger;
        ledger.Add(new BrokerMessage(firstEnvelope.BrokerMessageIdentifier));
        ledger.Add(new BrokerMessage(lastEnvelope.BrokerMessageIdentifier));
        bool? isWaitingWhenLastIsJoined = null;
        tracker.When(substitute => substitute.TrackIdentifier(lastEnvelope.BrokerMessageIdentifier))
            .Do(_ => isWaitingWhenLastIsJoined = ledger.AreWaitingForInput([lastEnvelope.BrokerMessageIdentifier]));
        using TrackingTestSequence sequence = new(context, 2);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(firstEnvelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        bool isWaitingWhileProcessed = ledger.AreWaitingForInput([firstEnvelope.BrokerMessageIdentifier]);
        Task<bool> nextTask = enumerator.MoveNextAsync().AsTask();
        await addTask.WaitAsync(Timeout);
        bool isWaitingForLast = ledger.AreWaitingForInput([firstEnvelope.BrokerMessageIdentifier]);

        addTask = sequence.AddAsync(lastEnvelope, true);
        (await nextTask.WaitAsync(Timeout)).ShouldBeTrue();
        bool isWaitingWhileLastIsProcessed = ledger.AreWaitingForInput([lastEnvelope.BrokerMessageIdentifier]);
        nextTask = enumerator.MoveNextAsync().AsTask();
        await addTask.WaitAsync(Timeout);
        (await nextTask.WaitAsync(Timeout)).ShouldBeFalse();

        isWaitingWhileProcessed.ShouldBeFalse();
        isWaitingForLast.ShouldBeTrue();
        isWaitingWhileLastIsProcessed.ShouldBeFalse();
        isWaitingWhenLastIsJoined.ShouldBe(false);
        ledger.AreWaitingForInput([firstEnvelope.BrokerMessageIdentifier]).ShouldBeFalse();
        context.DeliveryTransaction.IsInputClosed.ShouldBeTrue();
    }

    // E.g. none of the subscribers handles it
    [Fact]
    public async Task AddAsync_ShouldKeepWaitingForInput_WhenMessageIsIgnored()
    {
        ConsumerPipelineContext context = CreateContext(new HookLogger());
        using TrackingTestSequence sequence = new(context, 2);
        IMessageStreamEnumerable<IInboundEnvelope<TestEventOne>> stream = sequence.CreateStream<IInboundEnvelope<TestEventOne>>();
        await using IAsyncEnumerator<IInboundEnvelope<TestEventOne>> enumerator = stream.GetAsyncEnumerator();
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateInboundEnvelope(), false);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> nextTask = enumerator.MoveNextAsync().AsTask();
        await addTask.WaitAsync(Timeout);

        AddToSequenceResult result = await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);

        result.IsIgnored.ShouldBeTrue();
        context.DeliveryTransaction.IsWaitingForInput.ShouldBeTrue();

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        await Should.NotThrowAsync(async () => await Task.WhenAny(nextTask).WaitAsync(Timeout));
    }

    // The messages are either processed or consumed again, instead of waiting for the missing ones
    [Theory]
    [InlineData(null)]
    [InlineData(SequenceAbortReason.EnumerationAborted)]
    [InlineData(SequenceAbortReason.IncompleteSequence)]
    [InlineData(SequenceAbortReason.ConsumerAborted)]
    [InlineData(SequenceAbortReason.Disposing)]
    public async Task CompleteOrAbortAsync_ShouldStopWaitingForInput(SequenceAbortReason? abortReason)
    {
        HookLogger logger = new();
        ConsumerPipelineContext context = CreateContext(logger);
        using AbortTestSequence sequence = new(context);
        InboundEnvelope envelope = CreateEnvelope();
        context.Incarnation.Ledger.Add(new BrokerMessage(envelope.BrokerMessageIdentifier));
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();
        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> nextTask = enumerator.MoveNextAsync().AsTask();
        await addTask.WaitAsync(Timeout);
        bool isWaitingBefore = context.DeliveryTransaction.IsWaitingForInput;
        bool? isWaitingWhenAborting = null;
        logger.OnLog(
            "Aborting {SequenceType} '{SequenceId}' ({AbortReason})...",
            () => isWaitingWhenAborting = context.DeliveryTransaction.IsWaitingForInput);

        if (abortReason == null)
            await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
        else
            await sequence.AbortAsync(abortReason.Value).WaitAsync(Timeout);

        isWaitingBefore.ShouldBeTrue();
        isWaitingWhenAborting.ShouldBe(abortReason == null ? null : false);
        context.DeliveryTransaction.IsWaitingForInput.ShouldBeFalse();
        context.DeliveryTransaction.IsInputClosed.ShouldBeTrue();
        await Should.NotThrowAsync(async () => await Task.WhenAny(nextTask).WaitAsync(Timeout));
    }

    // The next message doesn't wait for a sequence that isn't pending anymore, and is committed also when the consumer is stopping
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortAsync_ShouldReportSkippedWhileStillPending_WhenIncompleteAndCommitIsCumulative(bool isStopping)
    {
        CumulativeCommitConsumer consumer = Substitute.For<CumulativeCommitConsumer>();
        List<TestSequence> sequences = [];
        bool? isPending = null;
        ChannelIncarnation incarnation = new(
            consumer,
            new CancellationToken(isStopping),
            onResolved: _ =>
            {
                isPending = sequences.Single().IsPending;
                return true;
            });
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            sequenceStore: new SequenceStore(Substitute.For<ISilverbackLogger>()) { Incarnation = incarnation });
        incarnation.Ledger.Add(new BrokerMessage(context.Envelope.BrokerMessageIdentifier));
        using TestSequence sequence = new(context);
        sequences.Add(sequence);

        await sequence.AbortAsync(SequenceAbortReason.IncompleteSequence).WaitAsync(Timeout);

        isPending.ShouldBe(true);
        context.DeliveryTransaction.Outcome.ShouldBe(DeliveryOutcome.Skipped);
    }

    [Fact]
    public async Task AbortAsync_ShouldLetTransactionManagerReportOutcome_WhenIncompleteAndCommitIsNotCumulative()
    {
        ConsumerPipelineContext context = CreateContext(new HookLogger());
        using TestSequence sequence = new(context);

        await sequence.AbortAsync(SequenceAbortReason.IncompleteSequence).WaitAsync(Timeout);

        context.DeliveryTransaction.Outcome.ShouldBeNull();
    }

    [Fact]
    public async Task AddAsync_ShouldPushMessage_WhenEnvelopeIsCustomImplementation()
    {
        using TestSequence sequence = new(CreateContext(new HookLogger()));
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        IInboundEnvelope envelope = Substitute.For<IInboundEnvelope>();
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = stream.GetAsyncEnumerator();

        Task<AddToSequenceResult> addTask = sequence.AddAsync(envelope, true);

        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        enumerator.Current.ShouldBe(envelope);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
        (await addTask.WaitAsync(Timeout)).PushedStreamsCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldNotThrow_WhenFilteredMessageIsUnhandled()
    {
        using TrackingTestSequence sequence = new(CreateContext(new HookLogger()), 2);

        // No stream accepts the message, which would throw because of throwIfUnhandled if it wasn't filtered
        AddToSequenceResult result = await sequence.AddAsync(CreateInboundEnvelope(true), true).WaitAsync(Timeout);

        result.IsSuccess.ShouldBeTrue();
        result.PushedStreamsCount.ShouldBe(0);
        sequence.Length.ShouldBe(0);
        sequence.GetCommitIdentifiers().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseFilteredMessage_WhenSequenceIsBeingCompleted(bool isFound)
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));

        // Found in the store by the reader, otherwise it's the new sequence started by the added message
        if (isFound)
            ((ISequenceImplementation)sequence).SetIsNew(false);

        // The sequence starts being completed (e.g. by the max wait time) after the checks at the beginning of the add
        sequence.OnNextAdd(() => typeof(SequenceBase<IInboundEnvelope>)
            .GetField("_isCompleting", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sequence, true));

        AddToSequenceResult result = await sequence.AddAsync(CreateInboundEnvelope(true), false).WaitAsync(Timeout);

        // The message is refused like a pushed one (added to the next sequence, or sharing the outcome of the sequence it started)
        result.IsSuccess.ShouldBe(!isFound);
        result.IsAborted.ShouldBe(!isFound);
        sequence.Length.ShouldBe(0);
    }

    [Fact]
    public async Task AddAsync_ShouldReturnAborted_WhenFilteredMessageIsAddedToAbortedSequence()
    {
        using TrackingTestSequence sequence = new(CreateContext(new HookLogger()), 2);
        await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);

        AddToSequenceResult result = await sequence.AddAsync(CreateInboundEnvelope(true), false).WaitAsync(Timeout);

        result.IsAborted.ShouldBeTrue();
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2500)]
    public async Task AddAsync_ShouldElapseTimeoutOnceDue(int timeoutMilliseconds)
    {
        FakeTimeProvider timeProvider = new();
        TimeSpan timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds);
        using TimeoutTrackingTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider), timeout, true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        timeProvider.Advance(timeout - TimeSpan.FromMilliseconds(1));
        await AssertTimeoutNotElapsedAsync(sequence);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(900)]
    [InlineData(1000)]
    public async Task AddAsync_ShouldElapseTimeoutOnceDue_WhenClockAdvancesWhileStartingTimer(int advancedMilliseconds)
    {
        HookTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromSeconds(2),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.WaitForStartedTimersAsync(1);

        // The sequence wakes up at least every second: let it wake up one second before the expiration, then advance while it starts
        // waiting again
        timeProvider.OnNextTimer(() => timeProvider.Advance(TimeSpan.FromMilliseconds(advancedMilliseconds)));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        // Advance to the expiration only once the sequence waits again, then leave the clock still
        if (advancedMilliseconds < 1000)
        {
            await timeProvider.WaitForStartedTimersAsync(3);
            timeProvider.Advance(TimeSpan.FromMilliseconds(1000 - advancedMilliseconds));
        }

        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldElapseTimeoutOnceDue_WhenClockAdvancesBeforeAndAfterStartingTimer()
    {
        HookTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromSeconds(2),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.WaitForStartedTimersAsync(1);

        // The sequence wakes up at least every second: let it wake up one second before the expiration, then advance to the expiration in
        // two steps while it starts waiting again
        timeProvider.OnNextTimer(
            () => timeProvider.Advance(TimeSpan.FromMilliseconds(500)),
            () => timeProvider.Advance(TimeSpan.FromMilliseconds(500)));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the sequence is disposed")]
    public async Task AddAsync_ShouldElapseTimeoutOnceDue_WhenExtendedRightAfterElapsing()
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(500);
        HookTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider), timeout, false);
        FieldInfo timeoutExpirationField = typeof(SequenceBase<IInboundEnvelope>)
            .GetField("_timeoutExpiration", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.WaitForStartedTimersAsync(1);

        // Simulate a message added concurrently, then advance to the new expiration before the sequence waits again
        timeProvider.OnNextTimer(() =>
        {
            timeoutExpirationField.SetValue(sequence, timeProvider.GetUtcNow().UtcDateTime.Add(timeout));
            timeProvider.Advance(timeout);
        });
        timeProvider.Advance(timeout);

        await AsyncTestingUtil.WaitAsync(() => sequence.TimeoutElapsedCount == 2);
        sequence.TimeoutElapsedCount.ShouldBe(2);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("aborted")]
    [InlineData("disposed")]
    public async Task AddAsync_ShouldStopTimeoutLoopWithoutWaitingForDelay_WhenSequenceEnds(string scenario)
    {
        // The clock never advances, so the delay of the timeout loop ends only when it's canceled
        FakeTimeProvider timeProvider = new();
        ConsumerPipelineContext context = CreateContext(new HookLogger(), timeProvider: timeProvider);
        using TimeoutTrackingTestSequence sequence = new(context, TimeSpan.FromHours(1), true);
        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        Task timeoutLoop = context.Incarnation.Dead;

        await Task.Delay(50);
        timeoutLoop.IsCompleted.ShouldBeFalse();

        switch (scenario)
        {
            case "completed":
                await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
                break;
            case "aborted":
                await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);
                break;
            case "disposed":
                await Task.Run(sequence.Dispose).WaitAsync(Timeout);
                break;
        }

        await timeoutLoop.WaitAsync(Timeout);

        timeoutLoop.Status.ShouldBe(TaskStatus.RanToCompletion);
        sequence.TimeoutElapsedCount.ShouldBe(0);
    }

    // The next incarnation might receive the missing messages
    [Theory]
    [InlineData(true, false, SequenceAbortReason.IncompleteSequence)]
    [InlineData(true, true, SequenceAbortReason.ConsumerAborted)]
    [InlineData(false, true, SequenceAbortReason.IncompleteSequence)]
    public async Task AddAsync_ShouldRollBackIncompleteSequence_WhenTimeoutElapsesWhileEndingAndCommitIsCumulative(
        bool isCommitCumulative,
        bool isEnding,
        SequenceAbortReason expectedReason)
    {
        FakeTimeProvider timeProvider = new();
        IConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        ConsumerPipelineContext context = CreateContext(new HookLogger(), timeProvider: timeProvider, consumer: consumer);
        using TimeoutTrackingTestSequence sequence = new(context, TimeSpan.FromSeconds(1), true);
        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        context.Incarnation.ReadCancellationToken = new CancellationToken(isEnding);

        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await AsyncTestingUtil.WaitAsync(() => context.TransactionManager.ReceivedCalls().Any());

        sequence.AbortReason.ShouldBe(expectedReason);
        await context.TransactionManager.Received(expectedReason == SequenceAbortReason.IncompleteSequence ? 1 : 0).RollbackAsync(null, true);
    }

    // The channel ends, or the timeout elapses, while the last message is being processed: the sequence is found pending, and completed when
    // it can be aborted
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortAsync_ShouldNotAbortSequence_WhenCompletedMeanwhile(bool isTimeout)
    {
        HookLogger logger = new();
        using TestSequence sequence = CreateSequence(logger);
        await using IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task completeTask = sequence.CompleteFromTestAsync();

        Task abortTask = isTimeout ? sequence.ElapseTimeoutFromTestAsync() : sequence.AbortAsync(SequenceAbortReason.ConsumerAborted);
        abortTask.IsCompleted.ShouldBeFalse();

        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
        await Task.WhenAll(addTask, completeTask, abortTask).WaitAsync(Timeout);

        sequence.IsComplete.ShouldBeTrue();
        sequence.IsAborted.ShouldBeFalse();
    }

    [Fact]
    public async Task AddAsync_ShouldMeasureTimeoutFromLastMessage_WhenTimeoutIsSliding()
    {
        FakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromSeconds(1),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);

        timeProvider.Advance(TimeSpan.FromMilliseconds(999));
        await AssertTimeoutNotElapsedAsync(sequence);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData(5, 5)]
    public async Task AddAsync_ShouldIgnoreChunkTimeoutOfEndpoint(int? timeoutMinutes, int expectedTimeoutMinutes)
    {
        ObservableFakeTimeProvider timeProvider = new();
        TestConsumerEndpointConfiguration endpointConfiguration = new("test")
        {
            Chunk = new ConsumerChunkSettings { Timeout = TimeSpan.FromMinutes(1) }
        };
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider, endpoint: endpointConfiguration.GetDefaultEndpoint()),
            timeoutMinutes == null ? null : TimeSpan.FromMinutes(timeoutMinutes.Value),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.WaitForStartedTimersAsync(1);

        // The timer waits for the last millisecond only if it found the timeout not elapsed yet
        timeProvider.Advance(TimeSpan.FromMinutes(expectedTimeoutMinutes) - TimeSpan.FromMilliseconds(1));
        await timeProvider.WaitForStartedTimersAsync(2);
        timeProvider.StartedTimers[1].ShouldBe(TimeSpan.FromMilliseconds(1));
        sequence.TimeoutElapsedCount.ShouldBe(0);

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldMeasureTimeoutFromFirstMessage_WhenTimeoutIsAbsolute()
    {
        FakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromSeconds(1),
            true,
            SequenceTimeoutMode.Absolute);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        timeProvider.Advance(TimeSpan.FromMilliseconds(900));
        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await AssertTimeoutNotElapsedAsync(sequence);

        timeProvider.Advance(TimeSpan.FromMilliseconds(100));
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldEnforceTimeoutAgainAtTimeoutInterval_WhenSequenceIsStillPendingOnceTimeoutElapsed()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromMilliseconds(200),
            false);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);

        await timeProvider.WaitForStartedTimersAsync(1);
        sequence.TimeoutElapsedCount.ShouldBe(0);

        for (int i = 1; i <= 4; i++)
        {
            (await timeProvider.ElapseNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(200));

            await AsyncTestingUtil.WaitAsync(() => sequence.TimeoutElapsedCount >= i);
            sequence.TimeoutElapsedCount.ShouldBeGreaterThanOrEqualTo(i);
        }
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the sequence is disposed")]
    public async Task AddAsync_ShouldNotEnforceTimeout_UntilFirstMessageIsPushed()
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(200);
        FakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider), timeout, false);
        bool isElapsedBeforePush = true;

        // Invoked while pushing the message: let the timeout elapse and leave the time to enforce it
        DelegateMessageFilter filter = new(_ =>
        {
            timeProvider.Advance(timeout);
            isElapsedBeforePush = sequence.TimeoutElapsed.Wait(TimeSpan.FromMilliseconds(200));
            return false;
        });
        sequence.CreateStream<IInboundEnvelope>([filter]);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);

        isElapsedBeforePush.ShouldBeFalse();
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
    }

    [Fact]
    public async Task AddAsync_ShouldEnforceTimeout_WhenFirstMessageIsFiltered()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromMilliseconds(200),
            false);

        await sequence.AddAsync(CreateInboundEnvelope(isFiltered: true), false).WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();

        await sequence.TimeoutElapsed.WaitAsync(Timeout);
        sequence.TimeoutElapsedCount.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldNotStartAnotherTimer_WhenTimeoutEndsSequence()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromMilliseconds(200),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        await AsyncTestingUtil.WaitAsync(() => !sequence.IsPending);
        sequence.IsPending.ShouldBeFalse();

        // Leave the time to start another timer
        await Task.Delay(50);

        timeProvider.StartedTimers.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AddAsync_ShouldNotEnforceTimeout_WhileSequenceIsCompleting()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromMilliseconds(200),
            false);
        FieldInfo isCompletingField = typeof(SequenceBase<IInboundEnvelope>)
            .GetField("_isCompleting", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Completing before the add starts the timer, which therefore never sees the sequence pending and not completing
        isCompletingField.SetValue(sequence, true);
        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        await timeProvider.ElapseNextTimerAsync();
        await timeProvider.WaitForStartedTimersAsync(3);

        sequence.TimeoutElapsedCount.ShouldBe(0);

        // The timer keeps checking and enforces the timeout once the sequence is no longer completing (e.g. the completion failed)
        isCompletingField.SetValue(sequence, false);
        await timeProvider.ElapseNextTimerAsync();
        await sequence.TimeoutElapsed.WaitAsync(Timeout);
    }

    // The last message might be still being processed when the timeout elapses
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task IsCompletedByTimeout_ShouldBeTrue_OnlyWhenTimeoutElapsedAndLastMessageWasNotAdded(
        bool isTimeoutElapsed,
        bool isLastMessageAdded)
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutCompletedTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider));
        IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task adding = sequence.AddAsync(CreateInboundEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> movingNext = enumerator.MoveNextAsync().AsTask();
        await adding.WaitAsync(Timeout);

        if (isLastMessageAdded)
        {
            adding = sequence.AddAsync(CreateInboundEnvelope(), true);
            (await movingNext.WaitAsync(Timeout)).ShouldBeTrue();
        }

        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBeFalse();

        if (isTimeoutElapsed)
        {
            await timeProvider.ElapseNextTimerAsync();
            await sequence.TimeoutElapsed.WaitAsync(Timeout);
        }

        if (isLastMessageAdded)
        {
            movingNext = enumerator.MoveNextAsync().AsTask();
            await adding.WaitAsync(Timeout);
        }
        else if (!isTimeoutElapsed)
        {
            await sequence.CompleteFromTestAsync().WaitAsync(Timeout);
        }

        (await movingNext.WaitAsync(Timeout)).ShouldBeFalse();
        await AsyncTestingUtil.WaitAsync(() => sequence.IsComplete, Timeout);
        sequence.IsComplete.ShouldBeTrue();
        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBe(isTimeoutElapsed && !isLastMessageAdded);
        await enumerator.DisposeAsync();
    }

    // E.g. a custom sequence declaring its length when the timeout elapses
    [Fact]
    public async Task IsCompletedByTimeout_ShouldBeTrue_WhenTotalLengthIsSetByTimeout()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutCompletedTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider), true);
        IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task adding = sequence.AddAsync(CreateInboundEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> movingNext = enumerator.MoveNextAsync().AsTask();
        await adding.WaitAsync(Timeout);

        await timeProvider.ElapseNextTimerAsync();

        (await movingNext.WaitAsync(Timeout)).ShouldBeFalse();
        await AsyncTestingUtil.WaitAsync(() => sequence.IsComplete, Timeout);
        sequence.TotalLength.ShouldBe(sequence.Length);
        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBeTrue();
        await enumerator.DisposeAsync();
    }

    // A custom sequence can recognize its last message on its own, instead of overriding IsLastMessage. The sequence can be already
    // processed and disposed by then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "DisposeOnUsingVariable", Justification = "The disposal is under test")]
    public async Task IsCompletedByTimeout_ShouldBeFalse_WhenCompletedAgainAfterTimeout(bool isDisposed)
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutCompletedTestSequence sequence = new(CreateContext(new HookLogger(), timeProvider: timeProvider));
        IAsyncEnumerator<IInboundEnvelope> enumerator = sequence.CreateStream<IInboundEnvelope>().GetAsyncEnumerator();
        Task adding = sequence.AddAsync(CreateInboundEnvelope(), true);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        Task<bool> movingNext = enumerator.MoveNextAsync().AsTask();
        await adding.WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        (await movingNext.WaitAsync(Timeout)).ShouldBeFalse();
        await AsyncTestingUtil.WaitAsync(() => sequence.IsComplete, Timeout);
        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBeTrue();

        if (isDisposed)
            sequence.Dispose();

        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);

        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBeFalse();
        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task IsCompletedByTimeout_ShouldBeFalse_WhenAbortedByTimeout()
    {
        ObservableFakeTimeProvider timeProvider = new();
        using TimeoutTrackingTestSequence sequence = new(
            CreateContext(new HookLogger(), timeProvider: timeProvider),
            TimeSpan.FromMilliseconds(200),
            true);

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        await AsyncTestingUtil.WaitAsync(() => sequence.IsAborted, Timeout);

        sequence.IsAborted.ShouldBeTrue();
        ((ISequenceImplementation)sequence).IsCompletedByTimeout.ShouldBeFalse();
    }

    [Fact]
    public async Task AddAsync_ShouldLogErrorAndEnforceTimeoutAgain_WhenTimeoutHandlingFails()
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        TaskCompletionSource errorLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLog("Error occurred executing timeout for {SequenceType} {SequenceId}", errorLogged.SetResult);
        using FailingTimeoutTestSequence sequence = new(CreateContext(logger, timeProvider: timeProvider));

        await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        await errorLogged.Task.WaitAsync(Timeout);
        await timeProvider.ElapseNextTimerAsync();
        await AsyncTestingUtil.WaitAsync(() => sequence.TimeoutElapsedCount >= 2);

        // The error is logged and the timer keeps enforcing the timeout, since the sequence is still pending
        sequence.TimeoutElapsedCount.ShouldBeGreaterThanOrEqualTo(2);
        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public void IsBeingConsumed_ShouldReturnTrue_WhenStreamIsCreated()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());
        bool isBeingConsumedBeforeCreatingStream = sequence.IsBeingConsumed;

        sequence.CreateStream<IInboundEnvelope>();

        isBeingConsumedBeforeCreatingStream.ShouldBeFalse();
        sequence.IsBeingConsumed.ShouldBeTrue();
    }

    [Fact]
    public void CompleteSequencerBehaviorsTask_ShouldCompleteSequencerBehaviorsTask()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());
        bool isCompletedBefore = sequence.SequencerBehaviorsTask.IsCompleted;

        ((ISequenceImplementation)sequence).CompleteSequencerBehaviorsTask();

        isCompletedBefore.ShouldBeFalse();
        sequence.SequencerBehaviorsTask.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task NotifyProcessingFailed_ShouldFailProcessingAndCompleteSequencerBehaviorsTask()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());
        InvalidOperationException exception = new("test");
        bool isCompletedBefore = sequence.SequencerBehaviorsTask.IsCompleted;

        ((ISequenceImplementation)sequence).NotifyProcessingFailed(exception);

        isCompletedBefore.ShouldBeFalse();
        sequence.SequencerBehaviorsTask.IsCompletedSuccessfully.ShouldBeTrue();
        (await Should.ThrowAsync<InvalidOperationException>(sequence.ProcessingCompletedTask.WaitAsync(Timeout))).ShouldBeSameAs(exception);
    }

    [Fact]
    public async Task AddAsync_ShouldThrow_WhenEnvelopeTypeIsNotSupported()
    {
        using ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute();
        using TypedTestSequence sequence = new(context);

        Exception exception = await Should.ThrowAsync<ArgumentException>(() => sequence.AddAsync(CreateEnvelope(), false));

        exception.Message.ShouldBe("Expected an envelope of type IInboundEnvelope`1.");
        sequence.Length.ShouldBe(0);
    }

    [Fact]
    public async Task AddAsync_ShouldLogAndRethrow_WhenMessageIsUnhandled()
    {
        HookLogger logger = new();
        bool isErrorLogged = false;
        logger.OnLog("Error occurred adding message to {SequenceType} '{SequenceId}'.", () => isErrorLogged = true);
        using TestSequence sequence = CreateSequence(logger);

        // No stream accepts the message
        await Should.ThrowAsync<UnhandledMessageException>(() => sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout));

        // The add semaphore is released: the next message can be added
        isErrorLogged.ShouldBeTrue();
        AddToSequenceResult result = await sequence.AddAsync(CreateEnvelope(), false).WaitAsync(Timeout);
        result.IsSuccess.ShouldBeTrue();
        result.PushedStreamsCount.ShouldBe(0);
        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, while the sequence is not disposed yet")]
    public async Task AddAsync_ShouldReturnFailed_WhenDisposedRightBeforeWaitingForSemaphore()
    {
        HookLogger logger = new();
        TestSequence sequence = CreateSequence(logger);
        bool isObjectDisposedLogged = false;

        // Dispose after the add checked whether the sequence is disposed and before it waits for the add semaphore, which is disposed
        logger.OnLog("Waiting for semaphore...", sequence.Dispose);
        logger.OnLog("Object disposed exception while waiting for semaphore", () => isObjectDisposedLogged = true);

        AddToSequenceResult result = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);

        result.ShouldBe(AddToSequenceResult.Failed);
        isObjectDisposedLogged.ShouldBeTrue();
        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public async Task AbortIfIncompleteAsync_ShouldAbortAndRollBack_WhenPending()
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        using TestSequence sequence = new(
            ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager, sequenceStore: sequenceStore));

        await sequence.AbortIfIncompleteAsync().WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.IncompleteSequence);
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        await sequenceStore.Received(1).RemoveAsync(sequence);
        await transactionManager.Received(1).RollbackAsync(null, true);
    }

    [Fact]
    public async Task AbortIfIncompleteAsync_ShouldNotAbort_WhenComplete()
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        using TestSequence sequence = new(
            ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager, sequenceStore: sequenceStore));
        await sequence.CompleteFromTestAsync().WaitAsync(Timeout);

        await sequence.AbortIfIncompleteAsync().WaitAsync(Timeout);

        sequence.IsComplete.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.None);
        await sequenceStore.DidNotReceive().RemoveAsync(Arg.Any<ISequence>());
        transactionManager.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task AbortAsync_ShouldThrow_WhenReasonIsNone()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => sequence.AbortAsync(SequenceAbortReason.None));

        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public async Task AbortAsync_ShouldThrow_WhenReasonIsErrorAndExceptionIsNull()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());

        await Should.ThrowAsync<ArgumentNullException>(() => sequence.AbortAsync(SequenceAbortReason.Error));

        sequence.IsPending.ShouldBeTrue();
    }

    [Fact]
    public async Task AbortAsync_ShouldRollBack_WhenReasonIsUndefined()
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        using TestSequence sequence = new(ConsumerPipelineContextHelper.CreateSubstitute(transactionManager: transactionManager));

        await sequence.AbortAsync((SequenceAbortReason)42).WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        await transactionManager.Received(1).RollbackAsync(null);
    }

    [Fact]
    public async Task AbortingTaskCompletionSource_ShouldReturnCompletedSource_WhenAborted()
    {
        using TestSequence sequence = new(ConsumerPipelineContextHelper.CreateSubstitute());

        await sequence.AbortAsync(SequenceAbortReason.IncompleteSequence).WaitAsync(Timeout);

        sequence.AbortingTaskCompletionSource.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked synchronously, before the disposal")]
    public void AbortingTaskCompletionSource_ShouldThrow_WhenNotAborted()
    {
        using TestSequence sequence = new(ConsumerPipelineContextHelper.CreateSubstitute());

        Action act = () => _ = sequence.AbortingTaskCompletionSource;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The sequence isn't aborted.");
    }

    [Fact]
    public async Task AbortAsync_ShouldRollBackAndNotifyFailure_WhenCommitFailsAfterEnumerationAbortedWithCustomTransactionManager()
    {
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        InvalidOperationException commitException = new("Commit failed.");
        transactionManager.CommitAsync().Returns(Task.FromException(commitException));
        using TestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new StopConsumerErrorPolicy(), transactionManager));

        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);

        // The stop policy doesn't handle the failed commit: the transaction is rolled back and the commit exception is notified
        Exception? exception = await Record.ExceptionAsync(() => sequence.ProcessingCompletedTask.WaitAsync(Timeout));
        exception.ShouldBeSameAs(commitException);
        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        sequence.AbortException.ShouldBeSameAs(commitException);
        await transactionManager.Received(1).RollbackAsync(commitException);
    }

    [Fact]
    public async Task GetCommitAndRollbackIdentifiers_ShouldReturnEmptyCollection_WhenIdentifiersAreNotTracked()
    {
        using TestSequence sequence = CreateSequence(new HookLogger());
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        Task<List<IInboundEnvelope>> enumerationTask = Task.Run(async () => await stream.ToListAsync());
        await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        (await enumerationTask.WaitAsync(Timeout)).Count.ShouldBe(1);

        sequence.GetCommitIdentifiers().ShouldBeEmpty();
        sequence.GetRollbackIdentifiers().ShouldBeEmpty();
    }

    [Fact]
    public async Task AddAsync_ShouldSkipFilteredMessage_WhenSequenceRefusesMessagesOnAbort()
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));
        ((ISequenceImplementation)sequence).SetIsNew(false);

        AddToSequenceResult result = await sequence.AddAsync(CreateInboundEnvelope(true), false).WaitAsync(Timeout);

        result.IsSuccess.ShouldBeTrue();
        result.PushedStreamsCount.ShouldBe(0);
        sequence.Length.ShouldBe(0);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("streams")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the add, before the disposal")]
    public async Task AddAsync_ShouldRefuseFilteredMessage_WhenAbortedAfterBeingFound(string aborted)
    {
        using AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), new SkipMessageErrorPolicy()));
        ((ISequenceImplementation)sequence).SetIsNew(false);
        Task? abortTask = null;

        // The sequence (or only its streams, e.g. by the publisher when another subscriber fails) is aborted after the checks at the
        // beginning of the add
        sequence.OnNextAdd(() =>
        {
            if (aborted == "sequence")
                abortTask = sequence.AbortAsync(SequenceAbortReason.EnumerationAborted);
            else
                ((MessageStreamProvider)sequence.StreamProvider).AbortIfPending();
        });

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateInboundEnvelope(true), false);

        // The sequence whose streams were aborted is aborted once the subscribers returned
        abortTask ??= sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test"));
        await abortTask.WaitAsync(Timeout);
        AddToSequenceResult result = await addTask.WaitAsync(Timeout);

        // The message didn't join the committed (or skipped) sequence and is added to the next one
        result.IsSuccess.ShouldBeFalse();
        result.IsAborted.ShouldBeFalse();
        (result.AbortTask?.IsCompleted).ShouldBe(true);
    }

    [Fact]
    public async Task Dispose_ShouldNotReleaseResources_WhenNotDisposing()
    {
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        using TestSequence sequence = CreateSequence(new HookLogger(), sequenceStore);

        // E.g. invoked by the finalizer of a derived class
        sequence.DisposeFromFinalizer();

        // Still usable: the disposed sequence would skip the abort
        await sequence.AbortAsync(SequenceAbortReason.ConsumerAborted).WaitAsync(Timeout);
        sequence.IsAborted.ShouldBeTrue();
        await sequenceStore.Received(1).RemoveAsync(sequence);
    }

    // Gives the timeout the real time to be enforced, if it wrongly were
    private static async Task AssertTimeoutNotElapsedAsync(TimeoutTrackingTestSequence sequence)
    {
        await Task.Delay(50);

        sequence.TimeoutElapsedCount.ShouldBe(0);
    }

    private static async Task<AddToSequenceResult> AddRefusedByTimeoutAsync(string abort)
    {
        ObservableFakeTimeProvider timeProvider = new();
        HookLogger logger = new();
        IErrorPolicy errorPolicy = abort == "retry" ? new RetryErrorPolicy { MaxFailedAttempts = 2 } : new SkipMessageErrorPolicy();
        using TimeoutTestSequence sequence = CreateTimeoutSequence(logger, errorPolicy, timeProvider);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream)
                {
                    // Just consume the stream
                }
            }
            catch (OperationCanceledException)
            {
                // The stream is aborted with the sequence
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();

        // The timer is held while handling the timeout, so that the sequence is still pending when the next message is added
        await timeProvider.ElapseNextTimerAsync();
        await sequence.TimeoutElapsed.WaitAsync(Timeout);

        TaskCompletionSource addRefused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.OnLog("Operation canceled, skipping add to {SequenceType} '{SequenceId}' and waiting until it is completed.", addRefused.SetResult);
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        await addRefused.Task.WaitAsync(Timeout);

        try
        {
            Task abortTask = abort switch
            {
                "skip" or "retry" => sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test")),
                "enumeration-aborted" => sequence.AbortAsync(SequenceAbortReason.EnumerationAborted),
                "incomplete" => sequence.AbortAsync(SequenceAbortReason.IncompleteSequence),
                "consumer-aborted" => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted),
                _ => sequence.AbortAsync(SequenceAbortReason.Disposing)
            };

            await abortTask.WaitAsync(Timeout);

            return await addTask.WaitAsync(Timeout);
        }
        finally
        {
            sequence.ReleaseTimeout();
        }
    }

    private static async Task<AddToSequenceResult> AddToSequenceAbortedAfterBeingFoundAsync(string abort, bool isDisposed, bool isFound = true)
    {
        IErrorPolicy errorPolicy = abort == "retry" ? new RetryErrorPolicy { MaxFailedAttempts = 2 } : new SkipMessageErrorPolicy();
        AbortTestSequence sequence = new(CreateErrorPolicyContext(new HookLogger(), errorPolicy));

        // Found in the store by the reader, otherwise it's the new sequence started by the added message
        if (isFound)
            ((ISequenceImplementation)sequence).SetIsNew(false);

        try
        {
            IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (IInboundEnvelope dummy in stream)
                    {
                        // Just consume the stream
                    }
                }
                catch (OperationCanceledException)
                {
                    // The stream is aborted with the sequence
                }
            });

            AddToSequenceResult firstResult = await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
            firstResult.IsSuccess.ShouldBeTrue();

            // Aborted after the reader found it pending, before the next message is added
            Task abortTask = abort switch
            {
                "skip" or "retry" => sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test")),
                "enumeration-aborted" => sequence.AbortAsync(SequenceAbortReason.EnumerationAborted),
                "incomplete" => sequence.AbortAsync(SequenceAbortReason.IncompleteSequence),
                "consumer-aborted" => sequence.AbortAsync(SequenceAbortReason.ConsumerAborted),
                _ => sequence.AbortAsync(SequenceAbortReason.Disposing)
            };
            await abortTask.WaitAsync(Timeout);

            if (isDisposed)
                sequence.Dispose();

            return await sequence.AddAsync(CreateEnvelope(), true).WaitAsync(Timeout);
        }
        finally
        {
            sequence.Dispose();
        }
    }

    // The subscriber stops enumerating while waiting for the next message (e.g. canceled by its own token), then the next message is pushed
    // before the sequence is aborted because the subscriber stopped enumerating, but nobody pulls it: returns the result of its add
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The subscriber task is awaited before the disposal")]
    private static async Task<AddToSequenceResult> AddUnpulledMessageToSequenceAbortedByEnumerationAsync(
        AbortTestSequence sequence,
        InboundEnvelope firstEnvelope)
    {
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TaskCompletionSource firstMessagePulled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource subscriberCancellationTokenSource = new();

        Task subscriberTask = Task.Run(async () =>
        {
            try
            {
                await foreach (IInboundEnvelope dummy in stream.WithCancellation(subscriberCancellationTokenSource.Token))
                {
                    firstMessagePulled.TrySetResult();
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped enumerating
            }
        });

        AddToSequenceResult firstResult = await sequence.AddAsync(firstEnvelope, true).WaitAsync(Timeout);
        firstResult.IsSuccess.ShouldBeTrue();
        await firstMessagePulled.Task.WaitAsync(Timeout);
        await subscriberCancellationTokenSource.CancelAsync();
        await subscriberTask.WaitAsync(Timeout);

        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(), true);
        await sequence.AbortAsync(SequenceAbortReason.EnumerationAborted).WaitAsync(Timeout);
        return await addTask.WaitAsync(Timeout);
    }

    private static List<string> TrackTransactionEvents(ConsumerTransactionManager transactionManager)
    {
        List<string> transactionEvents = [];
        transactionManager.Aborting.AddHandler(_ => TrackTransactionEvent("Aborting"));
        transactionManager.Aborted.AddHandler(_ => TrackTransactionEvent("Aborted"));
        return transactionEvents;

        ValueTask TrackTransactionEvent(string transactionEvent)
        {
            transactionEvents.Add(transactionEvent);
            return ValueTask.CompletedTask;
        }
    }

    private static TimeoutTestSequence CreateTimeoutSequence(HookLogger logger, IErrorPolicy errorPolicy, TimeProvider timeProvider) =>
        new(CreateErrorPolicyContext(logger, errorPolicy, timeProvider: timeProvider));

    private static ConsumerPipelineContext CreateErrorPolicyContext(
        HookLogger logger,
        IErrorPolicy errorPolicy,
        IConsumerTransactionManager? transactionManager = null,
        TimeProvider? timeProvider = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            services
                .AddSingleton(timeProvider ?? TimeProvider.System)
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker();

            services.AddSingleton<ISilverbackLogger<SequenceBase<IInboundEnvelope>>>(logger);
        });

        InboundEnvelope envelope = new(
            Stream.Null,
            [],
            new TestConsumerEndpointConfiguration("test") { ErrorPolicy = errorPolicy }.GetDefaultEndpoint(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        // A real transaction manager, tracking whether the error policy rolled back the consumer
        transactionManager ??= new ConsumerTransactionManager(
            ConsumerPipelineContextHelper.CreateSubstitute(),
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());

        return ConsumerPipelineContextHelper.CreateSubstitute(envelope, serviceProvider, transactionManager);
    }

    private static void EndIncarnation(ISequence sequence, string ending)
    {
        if (ending == "repositioned")
            sequence.Context.Incarnation.NotifyRepositioned();

        if (ending != "none")
            sequence.Context.Incarnation.ReadCancellationToken = new CancellationToken(true);
    }

    private static TestSequence CreateSequence(HookLogger logger, ISequenceStore? sequenceStore = null) =>
        new(CreateContext(logger, sequenceStore));

    private static ConsumerPipelineContext CreateContext(
        HookLogger logger,
        ISequenceStore? sequenceStore = null,
        TimeProvider? timeProvider = null,
        TestConsumerEndpoint? endpoint = null,
        IConsumer? consumer = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            services
                .AddSingleton(timeProvider ?? TimeProvider.System)
                .AddFakeLogger()
                .AddSilverback()
                .WithConnectionToMessageBroker();

            services.AddSingleton<ISilverbackLogger<SequenceBase<IInboundEnvelope>>>(logger);
        });

        return ConsumerPipelineContextHelper.CreateSubstitute(
            serviceProvider: serviceProvider,
            consumer: consumer,
            sequenceStore: sequenceStore,
            endpoint: endpoint);
    }

    private static InboundEnvelope CreateEnvelope() =>
        new(
            Stream.Null,
            [],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

    private static InboundEnvelope<TestEventOne> CreateInboundEnvelope(bool isFiltered = false) =>
        new(
            new TestEventOne(),
            Stream.Null,
            [],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset())
        {
            IsFiltered = isFiltered
        };

    private sealed class TestSequence : SequenceBase<IInboundEnvelope>
    {
        public TestSequence(ConsumerPipelineContext context)
            : base("test-sequence", context, enforceTimeout: false, trackIdentifiers: false)
        {
            TotalLength = 1;
        }

        public Task CompleteFromTestAsync() => CompleteAsync();

        public Task ElapseTimeoutFromTestAsync() => OnTimeoutElapsedAsync();

        public void DisposeFromFinalizer() => Dispose(false);
    }

    // Tracks the identifiers of the added messages and completes once the specified number of messages is added, like a batch
    private sealed class TrackingTestSequence : SequenceBase<IInboundEnvelope>
    {
        public TrackingTestSequence(ConsumerPipelineContext context, int totalLength)
            : base("tracking-test-sequence", context, enforceTimeout: false, trackIdentifiers: true)
        {
            TotalLength = totalLength;
        }
    }

    // By default, adds the message refused because of the abort to the next sequence, like the batches
    private sealed class AbortTestSequence : SequenceBase<IInboundEnvelope>
    {
        private readonly bool _isRefusedMessageAddedToNextSequence;

        private Action? _onNextAdd;

        public AbortTestSequence(
            ConsumerPipelineContext context,
            bool trackIdentifiers = false,
            bool isRefusedMessageAddedToNextSequence = true)
            : base("abort-test-sequence", context, enforceTimeout: true, trackIdentifiers: trackIdentifiers)
        {
            _isRefusedMessageAddedToNextSequence = isRefusedMessageAddedToNextSequence;
        }

        private protected override bool IsMessageRefusedByAbortAddedToNextSequence => _isRefusedMessageAddedToNextSequence;

        // Read by each add to extend the timeout, after checking that the sequence is pending and right before pushing the message
        private protected override SequenceTimeoutMode TimeoutMode
        {
            get
            {
                Interlocked.Exchange(ref _onNextAdd, null)?.Invoke();

                return SequenceTimeoutMode.Sliding;
            }
        }

        // Runs the action during the next add, to deterministically reproduce the sequence ending between its checks and the push
        public void OnNextAdd(Action action) => Interlocked.Exchange(ref _onNextAdd, action);

        public Task CompleteFromTestAsync() => CompleteAsync();
    }

    private sealed class DelegateMessageFilter : IMessageFilter
    {
        private readonly Func<object, bool> _mustProcess;

        public DelegateMessageFilter(Func<object, bool> mustProcess)
        {
            _mustProcess = mustProcess;
        }

        public bool MustProcess(object message) => _mustProcess(message);
    }

    // Runs an action right before the next timer is started, and optionally another one once the clock has been read afterward
    private sealed class HookTimeProvider : ObservableFakeTimeProvider
    {
        private TimerHook? _nextTimerHook;

        private Action? _onNextRead;

        public override DateTimeOffset GetUtcNow()
        {
            DateTimeOffset now = base.GetUtcNow();
            Interlocked.Exchange(ref _onNextRead, null)?.Invoke();

            return now;
        }

        // Must be called once the previous timer is started and before advancing the clock, so that the next timer is the one started
        // after the advance. The next read is the one of the thread starting the timer only if no other thread reads the clock.
        public void OnNextTimer(Action onStarting, Action? onNextRead = null) =>
            Interlocked.Exchange(ref _nextTimerHook, new TimerHook(onStarting, onNextRead));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerHook? hook = Interlocked.Exchange(ref _nextTimerHook, null);
            hook?.OnStarting.Invoke();

            ITimer timer = base.CreateTimer(callback, state, dueTime, period);

            // Set only now, since starting the timer reads the clock as well
            if (hook?.OnNextRead != null)
                Interlocked.Exchange(ref _onNextRead, hook.OnNextRead);

            return timer;
        }

        private sealed record TimerHook(Action OnStarting, Action? OnNextRead);
    }

    // Records the elapsed timeout, then aborts the sequence (as the base class does) or leaves it pending
    private sealed class TimeoutTrackingTestSequence : SequenceBase<IInboundEnvelope>
    {
        private readonly TaskCompletionSource _timeoutElapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly bool _abortsOnTimeout;

        private int _timeoutElapsedCount;

        public TimeoutTrackingTestSequence(
            ConsumerPipelineContext context,
            TimeSpan? timeout,
            bool abortsOnTimeout,
            SequenceTimeoutMode timeoutMode = SequenceTimeoutMode.Sliding)
            : base("timeout-tracking-test-sequence", context, enforceTimeout: true, timeout: timeout, trackIdentifiers: false)
        {
            _abortsOnTimeout = abortsOnTimeout;
            TimeoutMode = timeoutMode;
        }

        public Task TimeoutElapsed => _timeoutElapsed.Task;

        public int TimeoutElapsedCount => Volatile.Read(ref _timeoutElapsedCount);

        private protected override SequenceTimeoutMode TimeoutMode { get; }

        public Task CompleteFromTestAsync() => CompleteAsync();

        protected override Task OnTimeoutElapsedAsync()
        {
            Interlocked.Increment(ref _timeoutElapsedCount);
            _timeoutElapsed.TrySetResult();
            return _abortsOnTimeout ? base.OnTimeoutElapsedAsync() : Task.CompletedTask;
        }
    }

    private sealed class TypedTestSequence : SequenceBase<IInboundEnvelope<TestEventOne>>
    {
        public TypedTestSequence(ConsumerPipelineContext context)
            : base("typed-test-sequence", context)
        {
        }
    }

    // Completed by its second message, or by its timeout
    private sealed class TimeoutCompletedTestSequence : SequenceBase<IInboundEnvelope>
    {
        private readonly TaskCompletionSource _timeoutElapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly bool _setsTotalLengthOnTimeout;

        public TimeoutCompletedTestSequence(ConsumerPipelineContext context, bool setsTotalLengthOnTimeout = false)
            : base("timeout-completed-test-sequence", context, enforceTimeout: true, timeout: TimeSpan.FromMilliseconds(200))
        {
            _setsTotalLengthOnTimeout = setsTotalLengthOnTimeout;
            TotalLength = 2;
        }

        public Task TimeoutElapsed => _timeoutElapsed.Task;

        public Task CompleteFromTestAsync() => CompleteAsync();

        protected override Task OnTimeoutElapsedAsync()
        {
            if (_setsTotalLengthOnTimeout)
                TotalLength = Length;

            _timeoutElapsed.TrySetResult();
            return CompleteAsync();
        }
    }

    // Fails handling the elapsed timeout, leaving the sequence pending
    private sealed class FailingTimeoutTestSequence : SequenceBase<IInboundEnvelope>
    {
        private int _timeoutElapsedCount;

        public FailingTimeoutTestSequence(ConsumerPipelineContext context)
            : base(
                "failing-timeout-test-sequence",
                context,
                enforceTimeout: true,
                timeout: TimeSpan.FromMilliseconds(50),
                trackIdentifiers: false)
        {
        }

        public int TimeoutElapsedCount => Volatile.Read(ref _timeoutElapsedCount);

        protected override Task OnTimeoutElapsedAsync()
        {
            Interlocked.Increment(ref _timeoutElapsedCount);
            return Task.FromException(new InvalidOperationException("Timeout handling failed."));
        }
    }

    // Holds the timer while handling the elapsed timeout, so that the sequence is still pending after its timeout elapsed
    private sealed class TimeoutTestSequence : SequenceBase<IInboundEnvelope>
    {
        private readonly TaskCompletionSource _timeoutElapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _releaseTimeout = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeoutTestSequence(ConsumerPipelineContext context)
            : base("timeout-test-sequence", context, enforceTimeout: true, timeout: TimeSpan.FromMilliseconds(50), trackIdentifiers: false)
        {
        }

        public Task TimeoutElapsed => _timeoutElapsed.Task;

        public void ReleaseTimeout() => _releaseTimeout.TrySetResult();

        protected override Task OnTimeoutElapsedAsync()
        {
            _timeoutElapsed.TrySetResult();
            return _releaseTimeout.Task;
        }
    }

    // Runs the registered action (once) when the message with the specified template is logged, to deterministically reproduce
    // specific interleavings
    private sealed class HookLogger : ISilverbackLogger<SequenceBase<IInboundEnvelope>>, ILogger
    {
        private readonly ConcurrentDictionary<string, Action> _hooks = new();

        public ILogger InnerLogger => this;

        public void OnLog(string messageTemplate, Action action) => _hooks[messageTemplate] = action;

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                return;

            if (values.FirstOrDefault(value => value.Key == "{OriginalFormat}").Value is string messageTemplate &&
                _hooks.TryRemove(messageTemplate, out Action? action))
            {
                action.Invoke();
            }
        }
    }
}
