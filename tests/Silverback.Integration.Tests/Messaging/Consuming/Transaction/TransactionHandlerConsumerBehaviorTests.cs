// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Unbounded;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Consuming.Transaction;

public partial class TransactionHandlerConsumerBehaviorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldRollbackAndRethrowCommitException_WhenCommitFails()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        context.Consumer.CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("Commit failed.")));
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task Act() => behavior.HandleAsync(context, (_, _) => ValueTask.CompletedTask, CancellationToken.None).AsTask();

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(Act);

        exception.Message.ShouldBe("Commit failed.");
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitLastPulledMessage_WhenEnumerationStopsBeforeSequenceIsComplete()
    {
        TestOffset offset1 = new("test", "1");
        TestOffset offset2 = new("test", "2");
        using ConsumerPipelineContext context = CreateContext(offset1);
        TestSequence sequence = new(context, 10);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // Stop enumerating after pulling the second message: its push completes only when the next message is pulled, so it's
        // still pending when the processing completes
        Task processingTask = Task.Run(async () =>
        {
            int count = 0;

            await foreach (IInboundEnvelope dummy in stream)
            {
                if (++count == 2)
                    break;
            }
        });

        await behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(offset2), true);

        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);
        await sequence.DisposedTask.WaitAsync(Timeout);

        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.ToHashSet().SetEquals(new[] { offset1, offset2 })));
        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.EnumerationAborted);

        // Reported as aborted and removed from the store, otherwise the sequencer would retry adding to the disposed sequence
        addResult.IsAborted.ShouldBeTrue();
        await context.SequenceStore.Received(1).RemoveAsync(sequence);
    }

    [Theory]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(true, true, false, false, true, false)]
    [InlineData(false, false, true, false, false, true)]
    [InlineData(false, false, true, false, true, true)]
    [InlineData(false, true, false, true, false, false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldCommitOrAbort_WhenProcessingCompleted(
        bool isPending,
        bool isCompleting,
        bool isComplete,
        bool isAborted,
        bool isRepositioned,
        bool shouldCommit)
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset());

        if (isRepositioned)
            context.Incarnation.NotifyRepositioned();

        ISequence sequence = Substitute.For<ISequence>();
        sequence.Context.Returns(context);
        sequence.IsPending.Returns(isPending);
        sequence.IsCompleting.Returns(isCompleting);
        sequence.IsComplete.Returns(isComplete);
        sequence.IsAborted.Returns(isAborted);
        TaskCompletionSource disposedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sequence.When(substitute => substitute.Dispose()).Do(_ => disposedTaskCompletionSource.TrySetResult());
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = Task.CompletedTask;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await disposedTaskCompletionSource.Task.WaitAsync(Timeout);

        await context.Consumer.Received(shouldCommit ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await sequence.Received(shouldCommit ? 0 : 1).AbortAsync(SequenceAbortReason.EnumerationAborted);
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitAllMessages_WhenSequenceIsComplete()
    {
        TestOffset offset1 = new("test", "1");
        TestOffset offset2 = new("test", "2");
        using ConsumerPipelineContext context = CreateContext(offset1);
        TestSequence sequence = new(context, 2);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task processingTask = Task.Run(async () =>
        {
            await foreach (IInboundEnvelope dummy in stream)
            {
                // Just consume the stream
            }
        });

        await behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);
        AddToSequenceResult addResult = await sequence.AddAsync(CreateEnvelope(offset2), true).WaitAsync(Timeout);

        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);

        addResult.IsSuccess.ShouldBeTrue();
        sequence.IsComplete.ShouldBeTrue();
        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.ToHashSet().SetEquals(new[] { offset1, offset2 })));
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitFirstMessage_WhenEnumerationStopsWhileSequenceIsCompleting()
    {
        TestOffset offset1 = new("test", "1");
        TaskCompletionSource pulledTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope> batch)
        {
            await foreach (IInboundEnvelope dummy in batch)
            {
                pulledTaskCompletionSource.SetResult();
                await stopTaskCompletionSource.Task;
                break;
            }
        }

        using ConsumerPipelineContext context = CreateContext(offset1, HandleBatchAsync);
        TestSequence sequence = new(context, 10);
        Task processingTask = await PublishSequenceAsync(sequence);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The first message is pending until the next one is pulled, so the handler doesn't return yet (and its sequence processing
        // awaiter isn't started)
        AddToSequenceResult? addResult = null;
        Task handleTask = behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                addResult = await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask();
        await pulledTaskCompletionSource.Task.WaitAsync(Timeout);

        // Complete the sequence (as the batch timeout does) while the subscriber is still processing the first message: the completion
        // waits for the pending push
        Task completeTask = sequence.CompleteFromTestAsync();
        await Task.WhenAny(completeTask, Task.Delay(100));
        completeTask.IsCompleted.ShouldBeFalse();

        stopTaskCompletionSource.SetResult();

        await completeTask.WaitAsync(Timeout);
        await handleTask.WaitAsync(Timeout);
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        await sequence.DisposedTask.WaitAsync(Timeout);

        addResult.ShouldNotBeNull().IsSuccess.ShouldBeTrue();
        sequence.IsComplete.ShouldBeTrue();
        sequence.IsAborted.ShouldBeFalse();
        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.ToHashSet().SetEquals(new[] { offset1 })));
    }

    [Fact]
    public async Task HandleAsync_ShouldNotRedeliverLastPulledMessage_WhenEnumerationStopsWhileSequenceIsCompleting()
    {
        TestOffset offset1 = new("test", "1");
        TestOffset offset2 = new("test", "2");
        TaskCompletionSource pulledTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource stopTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task HandleBatchAsync(IAsyncEnumerable<IInboundEnvelope> batch)
        {
            int count = 0;

            await foreach (IInboundEnvelope dummy in batch)
            {
                if (++count < 2)
                    continue;

                pulledTaskCompletionSource.SetResult();
                await stopTaskCompletionSource.Task;
                break;
            }
        }

        using ConsumerPipelineContext context = CreateContext(offset1, HandleBatchAsync);
        TestSequence sequence = new(context, 10);
        Task processingTask = await PublishSequenceAsync(sequence);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);
        Task<AddToSequenceResult> addTask = sequence.AddAsync(CreateEnvelope(offset2), true);
        await pulledTaskCompletionSource.Task.WaitAsync(Timeout);

        // Complete the sequence (as the batch timeout does) while the subscriber is still processing the second message: the
        // completion waits for the pending push
        Task completeTask = sequence.CompleteFromTestAsync();
        await Task.WhenAny(completeTask, Task.Delay(100));
        completeTask.IsCompleted.ShouldBeFalse();

        stopTaskCompletionSource.SetResult();

        await completeTask.WaitAsync(Timeout);
        AddToSequenceResult addResult = await addTask.WaitAsync(Timeout);
        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        await sequence.DisposedTask.WaitAsync(Timeout);

        // Reported as successfully added, otherwise the sequencer would add the message to the next sequence (redelivering it)
        addResult.IsSuccess.ShouldBeTrue();
        sequence.IsComplete.ShouldBeTrue();

        // The second message isn't asserted: its identifier is tracked concurrently with the commit and might be committed only with
        // the next sequence
        await context.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).CommitAsync(Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Contains(offset1)));
    }

    [Fact]
    public async Task HandleAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenStopCancelsProcessing()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        using CancellationTokenSource cancellationTokenSource = new();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The consumer stop cancels the token passed to the pipeline and the subscriber honoring it throws
        await cancellationTokenSource.CancelAsync();

        await behavior.HandleAsync(
            context,
            (_, cancellationToken) => throw new OperationCanceledException(cancellationToken),
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        context.Envelope.Headers.Contains(DefaultMessageHeaders.FailedAttempts).ShouldBeFalse();
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
        await context.Consumer.Received(1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
    }

    [Fact]
    public async Task HandleAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenProcessingIsCanceledWhileIncarnationIsEnding()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The revocation ends the incarnation without canceling the token of the consumer
        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.Incarnation.ReadCancellationToken = new CancellationToken(true);
                throw new OperationCanceledException();
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
        await context.Consumer.Received(1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_ShouldAbortSequenceAsConsumerAborted_WhenCanceledWhileIncarnationIsEnding(bool isAddFailing)
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        TestSequence sequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // Either adding the message to the sequence or its subscriber is canceled, without canceling the token of the consumer
        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.Incarnation.ReadCancellationToken = new CancellationToken(true);

                if (isAddFailing)
                    throw new OperationCanceledException();

                pipelineContext.ProcessingTask = Task.FromException(new OperationCanceledException());
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await sequence.DisposedTask.WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_ShouldStopConsumer_WhenCommittedHandlerIsCanceledWhileIncarnationIsEnding(bool isSequence)
    {
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();
        OperationCanceledException exception = new("Commit failed.");
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"), callback: callback);
        TestSequence sequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());
        TaskCompletionSource processing = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task handling = behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.TransactionManager.Committed.AddHandler(_ =>
                {
                    pipelineContext.Incarnation.ReadCancellationToken = new CancellationToken(true);
                    throw exception;
                });

                if (isSequence)
                {
                    pipelineContext.SetSequence(sequence, true);
                    pipelineContext.ProcessingTask = processing.Task;
                }

                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask();

        if (isSequence)
        {
            // The sequence is committed in the background: if that failed before the handling returns, the handling would fail too
            await handling.WaitAsync(Timeout);
            await sequence.CompleteFromTestAsync();
            processing.SetResult();

            await sequence.DisposedTask.WaitAsync(Timeout);
            sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        }
        else
        {
            await Should.ThrowAsync<OperationCanceledException>(handling.WaitAsync(Timeout));
        }

        // The committed messages can't be rolled back anymore, so they don't belong to the ending: the commit failed
        await callback.Received(1).OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), exception);
        context.Consumer.ShouldHaveReceivedStopRequest(context.Envelope.BrokerMessageIdentifier);
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldApplyErrorPolicies_WhenOperationIsCanceledWithoutStoppingConsumer()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // An operation canceled for another reason (e.g. an HTTP request timing out) is a processing failure
        Task handling = behavior.HandleAsync(
            context,
            (_, _) => throw new OperationCanceledException(),
            CancellationToken.None).AsTask();

        await Should.ThrowAsync<OperationCanceledException>(handling.WaitAsync(Timeout));
        context.Consumer.Received(1).IncrementFailedAttempts(context.Envelope);
        context.Envelope.Headers.Contains(DefaultMessageHeaders.FailedAttempts).ShouldBeTrue();
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Theory]
    [InlineData("error policy callback failed")]
    [InlineData("stop callback failed")]
    [InlineData("publishing failed")]
    public async Task HandleAsync_ShouldRollBackAndStopConsumer_WhenErrorHandlingFails(string scenario)
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(
            offset,
            errorPolicy: scenario switch
            {
                "error policy callback failed" => new SkipMessageErrorPolicy(),
                "publishing failed" => new StopConsumerErrorPolicy { MessageToPublishFactory = (_, _) => throw new InvalidOperationException("Callback failed.") },
                _ => null
            },
            callback: scenario switch
            {
                "error policy callback failed" => CreateFailingSkipCallback(),
                "stop callback failed" => CreateFailingStopCallback(),
                _ => null
            });
        List<string> transactionEvents = [];
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task Act() => behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                TrackTransactionEvents(pipelineContext, transactionEvents);
                throw new InvalidOperationException("Processing failed.");
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        // The transaction is rolled back without committing the consumer, as when the error policies don't handle the error, and the
        // exception thrown by the error handling is rethrown
        Exception? exception = await Record.ExceptionAsync(Act);
        exception.ShouldNotBeNull();
        (exception.InnerException ?? exception).Message.ShouldBe("Callback failed.");
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Fact]
    public async Task HandleAsync_ShouldStopConsumerWithoutRollingBackAgain_WhenErrorHandlingFailsAfterErrorPolicyRolledBack()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(
            offset,
            errorPolicy: new RetryErrorPolicy { MessageToPublishFactory = (_, _) => throw new InvalidOperationException("Factory failed.") });
        List<string> transactionEvents = [];
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task Act() => behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                TrackTransactionEvents(pipelineContext, transactionEvents);
                throw new InvalidOperationException("Processing failed.");
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        // The retry error policy rolled back the transaction before the error handling failed
        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(Act);
        exception.Message.ShouldBe("Factory failed.");
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Fact]
    public async Task HandleAsync_ShouldRethrowErrorHandlingExceptionStopConsumerAndLog_WhenRollbackAfterErrorHandlingFailureFails()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset, callback: CreateFailingStopCallback(), useLoggerSubstitute: true);
        LoggerSubstitute<ConsumerTransactionManager> logger =
            (LoggerSubstitute<ConsumerTransactionManager>)context.ServiceProvider.GetRequiredService<ILogger<ConsumerTransactionManager>>();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task Act() => behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.TransactionManager.Aborting.AddHandler(_ => throw new InvalidOperationException("Rollback failed."));
                throw new InvalidOperationException("Processing failed.");
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        ErrorPolicyCallbackInvocationException exception = await Should.ThrowAsync<ErrorPolicyCallbackInvocationException>(Act);
        exception.InnerException.ShouldNotBeNull().Message.ShouldBe("Callback failed.");
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldHaveReceivedStopRequest(offset);

        // The rollback failure isn't hidden: it's logged, while the exception thrown by the error handling is rethrown
        logger.Received(LogLevel.Warning, typeof(InvalidOperationException), eventId: 1063, exceptionMessage: "Rollback failed.");
    }

    [Theory]
    [InlineData("error policy callback failed")]
    [InlineData("stop callback failed")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldRollBackSequenceAndStopConsumer_WhenSequenceErrorHandlingFails(string scenario)
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(
            offset,
            errorPolicy: scenario == "error policy callback failed" ? new SkipMessageErrorPolicy() : null,
            callback: scenario == "error policy callback failed" ? CreateFailingSkipCallback() : CreateFailingStopCallback());
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> transactionEvents = [];
        StopConsumerOnRequest(context, cancellationTokenSource);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                TrackTransactionEvents(pipelineContext, transactionEvents);
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTaskCompletionSource.Task;
                return ValueTask.CompletedTask;
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        // The subscriber fails while no message is being added (e.g., after the batch was completed by its max wait time) and the error
        // handling applied by the sequence abort fails
        processingTaskCompletionSource.SetException(new InvalidOperationException("Processing failed."));

        await sequence.DisposedTask.WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        ErrorPolicyCallbackInvocationException processingException =
            await Should.ThrowAsync<ErrorPolicyCallbackInvocationException>(sequence.ProcessingCompletedTask);
        processingException.InnerException.ShouldNotBeNull().Message.ShouldBe("Callback failed.");
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Fact]
    public async Task HandleAsync_ShouldAbortSequenceAsConsumerAborted_WhenStopCancelsProcessing()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The subscriber honors the token, which the consumer stop cancels while it's waiting for the next message
        CancellationToken cancellationToken = cancellationTokenSource.Token;
        Task processingTask = Task.Run(async () =>
        {
            await foreach (IInboundEnvelope dummy in stream.WithCancellation(cancellationToken))
            {
                // Just consume the stream
            }
        });

        await behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            cancellationToken).AsTask().WaitAsync(Timeout);

        await cancellationTokenSource.CancelAsync();

        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);
        await sequence.DisposedTask.WaitAsync(Timeout);

        sequence.IsAborted.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldAbortSequenceAsConsumerAbortedWithoutRethrowing_WhenStopCancelsAddingToSequence()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await cancellationTokenSource.CancelAsync();

        await behavior.HandleAsync(
            context,
            (pipelineContext, cancellationToken) =>
            {
                pipelineContext.SetSequence(sequence, true);
                throw new OperationCanceledException(cancellationToken);
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        await sequence.ProcessingCompletedTask.WaitAsync(Timeout);

        // Disposed, even though the sequence start failed
        await sequence.DisposedTask.WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Fact]
    public async Task HandleAsync_ShouldDisposeSequenceAndRethrow_WhenProcessingFailsAddingFirstMessageToSequence()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        TestSequence sequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The subscriber failure aborts the sequence, applying the error policies, and is rethrown adding the first message
        Task handling = behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                await sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test"));
                await sequence.ProcessingCompletedTask;
            },
            CancellationToken.None).AsTask();

        await Should.ThrowAsync<InvalidOperationException>(handling.WaitAsync(Timeout));

        // Disposed, even though the sequence start failed
        await sequence.DisposedTask.WaitAsync(Timeout);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
    }

    [Fact]
    public async Task HandleAsync_ShouldRethrow_WhenOperationCanceledWithoutStoppingConsumerFailsSequence()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());
        StopConsumerOnRequest(context, cancellationTokenSource);

        // An operation canceled for another reason (e.g. an HTTP request timing out) aborts the sequence and the stop error policy
        // stops the consumer, canceling the token, before the failure is rethrown adding the message to the sequence
        Task handling = behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                await sequence.AbortAsync(SequenceAbortReason.Error, new TaskCanceledException("Unrelated timeout"));
                await sequence.ProcessingCompletedTask;
            },
            cancellationTokenSource.Token).AsTask();

        await Should.ThrowAsync<TaskCanceledException>(handling.WaitAsync(Timeout));
        cancellationTokenSource.IsCancellationRequested.ShouldBeTrue();
        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Theory]
    [InlineData("processing failed")]
    [InlineData("aborted by error")]
    [InlineData("error handling failed")]
    [InlineData("error policy failed")]
    [InlineData("processing already completed")]
    [InlineData("commit failed after enumeration aborted")]
    public async Task HandleAsync_ShouldRequestStop_WhenSequenceErrorHandlingStopsConsumer(string scenario)
    {
        TestOffset offset = new("test", "1");
        IErrorPolicyCallback? callback = scenario switch
        {
            "error handling failed" => CreateFailingStopCallback(),
            "error policy failed" => CreateFailingSkipCallback(),
            _ => null
        };
        using ConsumerPipelineContext context = CreateContext(
            offset,
            errorPolicy: scenario == "error policy failed" ? new SkipMessageErrorPolicyBuilder().Build() : null,
            callback: callback);
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StopConsumerOnRequest(context, cancellationTokenSource);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                if (scenario == "commit failed after enumeration aborted")
                {
                    pipelineContext.TransactionManager.Committing.AddHandler(_ =>
                        ValueTask.FromException(new InvalidOperationException("Commit failed.")));
                }

                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTaskCompletionSource.Task;
                return ValueTask.CompletedTask;
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        // The awaiter of the sequence is running in the background
        context.Incarnation.Dead.IsCompleted.ShouldBeFalse();

        // The subscriber fails while no message is being added (e.g., after the batch was completed by its max wait time), or the sequence
        // is aborted by an error while the subscriber returns (e.g., when the max wait time elapses, see BatchSequence): the stop error
        // policy applied by the sequence abort stops the consumer, canceling the token, but no reader rethrows the exception. When the
        // error handling fails (the stop callback or the callback of the skip error policy throws), the consumer is stopped before the
        // exception is rethrown. The processing of the sequence might be completed already. The failed commit of the sequence whose
        // subscriber stopped enumerating it is handled like an error as well.
        if (scenario == "aborted by error")
        {
            await sequence.AbortAsync(SequenceAbortReason.Error, new InvalidOperationException("test"));
            processingTaskCompletionSource.SetResult();
        }
        else if (scenario == "commit failed after enumeration aborted")
        {
            processingTaskCompletionSource.SetResult();
        }
        else
        {
            if (scenario == "processing already completed")
                ((ISequenceImplementation)sequence).NotifyProcessingCompleted();

            processingTaskCompletionSource.SetException(new InvalidOperationException("test"));
        }

        await WaitPendingTasksAsync(context);

        sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
        context.Consumer.ShouldHaveReceivedStopRequest(offset);
    }

    [Fact]
    public async Task HandleAsync_ShouldWaitForRunningAbortWithoutCommitting_WhenSequenceIsAbortedWhileCompleting()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        TaskCompletionSource<bool> aborting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseAbort = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.Context.Returns(context);
        sequence.IsCompleting.Returns(true);
        sequence.IsAborted.Returns(true);
        sequence.AbortReason.Returns(SequenceAbortReason.EnumerationAborted);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The max wait time aborted the sequence while it was being completed, after the subscriber returned (see
        // SequenceBase.CompleteAsync): the abort, still in progress when the awaiter checks the sequence, commits it
        sequence.AbortAsync(SequenceAbortReason.EnumerationAborted, Arg.Any<Exception?>()).Returns(async _ =>
        {
            aborting.TrySetResult(true);
            await releaseAbort.Task.WaitAsync(Timeout);
        });

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = Task.CompletedTask;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await aborting.Task.WaitAsync(Timeout);
        context.Incarnation.Dead.IsCompleted.ShouldBeFalse();

        releaseAbort.SetResult(true);
        await WaitPendingTasksAsync(context);

        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Theory]
    [InlineData("error handled")]
    [InlineData("error handled while stopping")]
    [InlineData("stop cancellation rollback failed")]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldNotRequestStop_WhenSequenceErrorHandlingDoesNotStopConsumer(string scenario)
    {
        using ConsumerPipelineContext context = CreateContext(
            new TestOffset("test", "1"),
            errorPolicy: scenario != "stop cancellation rollback failed" ? new SkipMessageErrorPolicyBuilder().Build() : null);
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context, 10);
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The skip error policy handles the error, also while a concurrent stop cancels the token. The rollback of the sequence aborted by the
        // consumer stop fails the processing, but the error policies aren't involved.
        if (scenario == "stop cancellation rollback failed")
        {
            context.Consumer.RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>())
                .Returns(_ => ValueTask.FromException(new InvalidOperationException("Rollback failed.")));
        }

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTaskCompletionSource.Task;
                return ValueTask.CompletedTask;
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        if (scenario != "error handled")
            await cancellationTokenSource.CancelAsync();

        processingTaskCompletionSource.SetException(
            scenario == "stop cancellation rollback failed"
                ? new OperationCanceledException(cancellationTokenSource.Token)
                : new InvalidOperationException("test"));

        await sequence.DisposedTask.WaitAsync(Timeout);
        await WaitPendingTasksAsync(context);

        sequence.AbortReason.ShouldBe(
            scenario == "stop cancellation rollback failed" ? SequenceAbortReason.ConsumerAborted : SequenceAbortReason.Error);
        context.Consumer.ShouldNotHaveReceivedStopRequest();
    }

    [Fact]
    public async Task HandleAsync_ShouldAbortSequenceOnceWithoutCommitting_WhenSequenceHasAnotherTransactionManager()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        InvalidOperationException exception = new("test");
        IConsumerTransactionManager sequenceTransactionManager = Substitute.For<IConsumerTransactionManager>();
        TaskCompletionSource processingTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The abort sets the abort reason, as the SequenceBase does
        ISequence sequence = Substitute.For<ISequence>();
        using ConsumerPipelineContext sequenceContext = ConsumerPipelineContextHelper.CreateSubstitute(
            transactionManager: sequenceTransactionManager,
            consumer: context.Consumer,
            sequence: sequence);
        SequenceAbortReason abortReason = SequenceAbortReason.None;
        sequence.Context.Returns(sequenceContext);
        sequence.AbortReason.Returns(_ => abortReason);
        sequence.AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>()).Returns(callInfo =>
        {
            abortReason = callInfo.Arg<SequenceAbortReason>();
            return Task.CompletedTask;
        });

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTaskCompletionSource.Task;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        // The subscriber fails while no message is being added (e.g., after the batch was completed by its max wait time)
        processingTaskCompletionSource.SetException(exception);
        await WaitPendingTasksAsync(context);

        await sequence.Received(1).AbortAsync(Arg.Any<SequenceAbortReason>(), Arg.Any<Exception?>());
        await sequence.Received(1).AbortAsync(SequenceAbortReason.Error, exception);
        await sequenceTransactionManager.DidNotReceive().CommitAsync();
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldRethrow_WhenOperationCanceledWithoutStoppingConsumerFailsUnboundedSequence()
    {
        using ConsumerPipelineContext context = CreateContext(new TestOffset("test", "1"));
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence unboundedSequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());
        StopConsumerOnRequest(context, cancellationTokenSource);

        // An operation canceled for another reason (e.g. an HTTP request timing out) aborts the unbounded sequence and the stop error
        // policy stops the consumer, canceling the token, before the failure is rethrown pushing the message to the sequence
        Task handling = behavior.HandleAsync(
            context,
            async (pipelineContext, _) =>
            {
                TaskCanceledException exception = new("Unrelated timeout");
                pipelineContext.UnboundedSequence = unboundedSequence;
                await unboundedSequence.AbortAsync(SequenceAbortReason.Error, exception);
                throw exception;
            },
            cancellationTokenSource.Token).AsTask();

        await Should.ThrowAsync<TaskCanceledException>(handling.WaitAsync(Timeout));
        cancellationTokenSource.IsCancellationRequested.ShouldBeTrue();
        unboundedSequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
    }

    [Fact]
    public async Task HandleAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenStopCancelsUnboundedSequenceProcessing()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence unboundedSequence = new(context, 10);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await cancellationTokenSource.CancelAsync();

        // The subscriber honoring the token canceled by the consumer stop aborts the unbounded sequence and the cancellation is rethrown
        // pushing the message to the sequence
        await behavior.HandleAsync(
            context,
            async (pipelineContext, cancellationToken) =>
            {
                OperationCanceledException exception = new(cancellationToken);
                pipelineContext.UnboundedSequence = unboundedSequence;
                await unboundedSequence.AbortAsync(SequenceAbortReason.ConsumerAborted, exception);
                throw exception;
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        context.Envelope.Headers.Contains(DefaultMessageHeaders.FailedAttempts).ShouldBeFalse();
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.Consumer.ShouldNotHaveReceivedStopRequest();
        await context.Consumer.Received(1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
    }

    [Fact]
    public async Task HandleAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenStopCancelsProcessingWhileUnboundedSequenceIsAborting()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        using CancellationTokenSource cancellationTokenSource = new();
        ISequence unboundedSequence = Substitute.For<ISequence>();
        unboundedSequence.IsAborted.Returns(true);
        unboundedSequence.AbortReason.Returns(SequenceAbortReason.None);
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await cancellationTokenSource.CancelAsync();

        // A subscriber honoring the token canceled by the consumer stop throws while the unbounded sequence is being aborted (e.g. by
        // the stream subscriber honoring it as well), after its state is switched but before its abort reason is set
        await behavior.HandleAsync(
            context,
            (pipelineContext, cancellationToken) =>
            {
                pipelineContext.UnboundedSequence = unboundedSequence;
                throw new OperationCanceledException(cancellationToken);
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        context.Consumer.DidNotReceive().IncrementFailedAttempts(Arg.Any<IInboundEnvelope>());
        context.Envelope.Headers.Contains(DefaultMessageHeaders.FailedAttempts).ShouldBeFalse();
        context.Consumer.ShouldNotHaveReceivedStopRequest();
        await context.Consumer.Received(1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
    }

    [Fact]
    public void SortIndex_ShouldReturnTransactionHandlerSortIndex()
    {
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        behavior.SortIndex.ShouldBe(BrokerBehaviorsSortIndexes.Consumer.TransactionHandler);
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitAndDisposeContext_WhenMessageIsProcessed()
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset);
        ScopedService? scopedService = null;
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                scopedService = pipelineContext.ServiceProvider.GetRequiredService<ScopedService>();
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await context.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
        await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        scopedService.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, true, true, false, "Committed")]
    [InlineData(false, false, true, false, "Committed")]
    [InlineData(false, true, false, false, "Committed")]
    [InlineData(false, true, true, false, "Skipped")]
    [InlineData(false, true, true, true, "Skipped")]
    [SuppressMessage("ReSharper", "GenericEnumeratorNotDisposed", Justification = "Disposed by the code under test")]
    public async Task HandleAsync_ShouldCommitDiscardedMessageOnlyIfNotCommittingPendingSequences_WhenCommitIsCumulative(
        bool isPublished,
        bool isCommitCumulative,
        bool isOtherSequencePending,
        bool isEnding,
        string expectedOutcome)
    {
        TestOffset offset = new("test", "1");
        IConsumer consumer = isCommitCumulative ? Substitute.For<CumulativeCommitConsumer>() : Substitute.For<IConsumer>();
        ISequenceStore sequenceStore = Substitute.For<ISequenceStore>();
        ISequence pendingSequence = Substitute.For<ISequence>();
        pendingSequence.IsPending.Returns(true);
        sequenceStore.GetEnumerator().Returns(_ => (isOtherSequencePending ? [pendingSequence] : Enumerable.Empty<ISequence>()).GetEnumerator());
        IConsumerBehavior sequencer = Substitute.For<IConsumerBehavior>();
        sequencer.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Sequencer);
        IConsumerBehavior publisher = Substitute.For<IConsumerBehavior>();
        publisher.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Publisher);
        using ConsumerPipelineContext context = CreateContext(
            offset,
            consumer: consumer,
            sequenceStore: sequenceStore,
            pipeline: [sequencer, publisher]);
        context.Incarnation.ReadCancellationToken = new CancellationToken(isEnding);
        ScopedService? scopedService = null;
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The message is either published or discarded by the sequencer (e.g., a duplicated chunk), while another sequence might be
        // pending (e.g., a batch)
        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                scopedService = pipelineContext.ServiceProvider.GetRequiredService<ScopedService>();
                pipelineContext.CurrentStepIndex = isPublished ? 1 : 0;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        // With Kafka, the handlers of the transaction aren't invoked while another sequence is pending
        await consumer.Received(expectedOutcome == "Committed" ? 1 : 0).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));

        if (consumer is CumulativeCommitConsumer cumulativeCommitConsumer)
        {
            await cumulativeCommitConsumer.Received(expectedOutcome == "Skipped" ? 1 : 0).CommitSkippedAsync(
                Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
        }

        await consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        scopedService.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        context.DeliveryTransaction.Outcome.ToString().ShouldBe(expectedOutcome);
    }

    // A behavior can return just because the processing was canceled
    [Theory]
    [InlineData("dropped", false)]
    [InlineData("dropped", true)]
    [InlineData("discarded by sequencer", true)]
    public async Task HandleAsync_ShouldReleaseMessageThatWasNotPublished_WhenItIsConsumedAgain(string scenario, bool isCommitCumulative)
    {
        RequestHandlingConsumer consumer = isCommitCumulative
            ? RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>()
            : RequestHandlingConsumer.CreateSubstitute();
        ISilverbackLogger<TransactionHandlerConsumerBehavior> logger = Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>();
        using ConsumerPipelineContext context = CreateContext(
            new TestOffset("test", "1"),
            consumer: consumer,
            pipeline:
            [
                Substitute.For<IConsumerBehavior>(),
                new SequencerConsumerBehavior([], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>())
            ]);
        TransactionHandlerConsumerBehavior behavior = new(logger);

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.CurrentStepIndex = scenario == "dropped" ? 0 : 1;
                pipelineContext.Incarnation.RequestStop();
                pipelineContext.Incarnation.ReadCancellationToken = new CancellationToken(true);
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await consumer.DidNotReceive().CommitSkippedAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        context.DeliveryTransaction.Outcome.ShouldBe(DeliveryOutcome.Released);
        logger.DidNotReceive().IsEnabled(IntegrationLogEvents.DroppedMessageSkipped);
    }

    [Theory]
    [InlineData("dropped", true, true)]
    [InlineData("dropped", false, true)]
    [InlineData("discarded by sequencer", true, false)]
    [InlineData("discarded by sequencer", false, false)]
    [InlineData("published", true, false)]
    [InlineData("published", false, false)]
    public async Task HandleAsync_ShouldLogOnlyDroppedMessage(string scenario, bool isCommitCumulative, bool isLogged)
    {
        IConsumer consumer = isCommitCumulative ? Substitute.For<CumulativeCommitConsumer>() : Substitute.For<IConsumer>();
        IConsumerBehavior publisher = Substitute.For<IConsumerBehavior>();
        publisher.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Publisher);
        ISilverbackLogger<TransactionHandlerConsumerBehavior> logger = Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>();
        using ConsumerPipelineContext context = CreateContext(
            new TestOffset("test", "1"),
            consumer: consumer,
            pipeline:
            [
                Substitute.For<IConsumerBehavior>(),
                new SequencerConsumerBehavior([], Substitute.For<ISilverbackLogger<SequencerConsumerBehavior>>()),
                publisher
            ]);
        TransactionHandlerConsumerBehavior behavior = new(logger);

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.CurrentStepIndex = scenario switch
                {
                    "dropped" => 0,
                    "discarded by sequencer" => 1,
                    _ => 2
                };

                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        logger.Received(isLogged ? 1 : 0).IsEnabled(IntegrationLogEvents.DroppedMessageSkipped);
    }

    [Theory]
    [InlineData(true, SequenceAbortReason.None, 0, true)]
    [InlineData(true, SequenceAbortReason.None, 1, false)]
    [InlineData(false, SequenceAbortReason.EnumerationAborted, 0, true)]
    [InlineData(false, SequenceAbortReason.EnumerationAborted, 1, false)]
    [InlineData(false, SequenceAbortReason.ConsumerAborted, 0, false)]
    [InlineData(false, SequenceAbortReason.Error, 0, false)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task HandleAsync_ShouldLogDroppedSequence_WhenSkipped(
        bool isComplete,
        SequenceAbortReason abortReason,
        int lastStepIndex,
        bool isLogged)
    {
        IConsumerBehavior publisher = Substitute.For<IConsumerBehavior>();
        publisher.SortIndex.Returns(BrokerBehaviorsSortIndexes.Consumer.Publisher);
        ISilverbackLogger<TransactionHandlerConsumerBehavior> logger = Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>();
        using ConsumerPipelineContext context = CreateContext(
            new TestOffset("test", "1"),
            consumer: RequestHandlingConsumer.CreateSubstitute<CumulativeCommitConsumer>(),
            pipeline: [Substitute.For<IConsumerBehavior>(), publisher]);
        ISequence sequence = Substitute.For<ISequence>();
        sequence.Context.Returns(context);
        sequence.IsComplete.Returns(isComplete);
        sequence.AbortReason.Returns(abortReason);
        TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sequence.When(substitute => substitute.Dispose()).Do(_ => disposed.TrySetResult());
        TransactionHandlerConsumerBehavior behavior = new(logger);

        await behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.CurrentStepIndex = lastStepIndex;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        await disposed.Task.WaitAsync(Timeout);

        logger.Received(isLogged ? 1 : 0).IsEnabled(IntegrationLogEvents.DroppedMessageSkipped);
    }

    [Theory]
    [InlineData("error claimed by abort", false)]
    [InlineData("error claimed by pipeline", true)]
    [InlineData("other exception", true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The pipeline completes before the disposal")]
    public async Task HandleAsync_ShouldApplyErrorPoliciesUnlessAppliedByUnboundedSequenceAbort(string scenario, bool expectedAreErrorPoliciesApplied)
    {
        TestOffset offset = new("test", "1");
        using ConsumerPipelineContext context = CreateContext(offset, errorPolicy: new SkipMessageErrorPolicy());
        using ConsumerPipelineContext sequenceContext = CreateContext(new TestOffset("test", "0"));
        using UnboundedSequence unboundedSequence = new("unbounded", sequenceContext);
        InvalidOperationException abortException = new("Subscriber failed.");
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        // The stream subscriber failed and aborted the unbounded sequence, either while no message was being added (the abort applies
        // the error policies then) or while this message was being added (its pipeline applies them). Another subscriber might fail with
        // another exception instead.
        if (scenario == "error claimed by pipeline")
            unboundedSequence.BeginAdd();

        await unboundedSequence.AbortAsync(SequenceAbortReason.Error, abortException).WaitAsync(Timeout);

        if (scenario == "error claimed by pipeline")
            unboundedSequence.EndAdd().ShouldBeTrue();
        else
            unboundedSequence.TryClaimErrorForAbort().ShouldBeTrue();

        Exception thrownException = scenario == "other exception" ? new InvalidOperationException("Other subscriber failed.") : abortException;

        Task Act() => behavior.HandleAsync(
            context,
            (pipelineContext, _) =>
            {
                pipelineContext.UnboundedSequence = unboundedSequence;
                throw thrownException;
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        Exception? exception = await Record.ExceptionAsync(Act);

        if (expectedAreErrorPoliciesApplied)
        {
            // The skip error policy commits the message
            exception.ShouldBeNull();
            await context.Consumer.Received(1).CommitAsync(
                Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
            await context.Consumer.DidNotReceive().RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            context.Consumer.ShouldNotHaveReceivedStopRequest();
        }
        else
        {
            // The message is rolled back and the consumer stopped, without skipping the message a second time
            exception.ShouldBeSameAs(abortException);
            await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            await context.Consumer.Received(1).RollbackAsync(
                Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(offset)));
            context.Consumer.ShouldHaveReceivedStopRequest(offset);
        }
    }

    [Fact]
    public async Task HandleAsync_ShouldDisposeContextOfNextMessagesAndCommitSequence_WhenEndIsProcessed()
    {
        TestOffset offset1 = new("test", "1");
        TestOffset offset2 = new("test", "2");
        TestOffset offset3 = new("test", "3");
        using ConsumerPipelineContext context1 = CreateContext(offset1);
        using ConsumerPipelineContext context2 = CreateContext(offset2);
        using ConsumerPipelineContext context3 = CreateContext(offset3);
        TestSequence sequence = new(context1, 3);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());
        TaskCompletionSource subscriberRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task processingTask = Task.Run(async () =>
        {
            await foreach (IInboundEnvelope dummy in stream)
            {
                // Just consume the stream
            }

            await subscriberRelease.Task;
        });

        await behavior.HandleAsync(
            context1,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        ScopedService? scopedService2 = null;
        await behavior.HandleAsync(
            context2,
            async (pipelineContext, _) =>
            {
                scopedService2 = pipelineContext.ServiceProvider.GetRequiredService<ScopedService>();
                pipelineContext.SetSequence(sequence, false);
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            CancellationToken.None).AsTask().WaitAsync(Timeout);

        // The processing takes place in the context of the first message: the context of the next message is disposed right away, while
        // the sequence is committed only once complete
        scopedService2.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        await context1.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());

        ScopedService? scopedService3 = null;
        TaskCompletionSource endAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task handleEndTask = behavior.HandleAsync(
            context3,
            async (pipelineContext, _) =>
            {
                scopedService3 = pipelineContext.ServiceProvider.GetRequiredService<ScopedService>();
                pipelineContext.SetSequence(sequence, false);
                pipelineContext.SetIsSequenceEnd();
                await sequence.AddAsync(pipelineContext.Envelope, true);

                // The pipeline returns synchronously from here to the wait for the processing
                endAdded.SetResult();
            },
            CancellationToken.None).AsTask();

        // The end of the sequence awaits its processing, including the commit
        await endAdded.Task.WaitAsync(Timeout);
        await Task.WhenAny(handleEndTask, Task.Delay(100));
        handleEndTask.IsCompleted.ShouldBeFalse();

        subscriberRelease.SetResult();
        await handleEndTask.WaitAsync(Timeout);

        sequence.ProcessingCompletedTask.IsCompletedSuccessfully.ShouldBeTrue();
        scopedService3.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        await context1.Consumer.Received(1).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context1.Consumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers =>
                identifiers.ToHashSet().SetEquals(new[] { offset1, offset2, offset3 })));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleAsync_ShouldAbortSequenceAndAwaitItsProcessing_WhenProcessingOfNextMessageFails(bool isStopCancellation)
    {
        TestOffset offset1 = new("test", "1");
        using ConsumerPipelineContext context1 = CreateContext(offset1);
        using ConsumerPipelineContext context2 = CreateContext(new TestOffset("test", "2"));
        using CancellationTokenSource cancellationTokenSource = new();
        TestSequence sequence = new(context1, 10);
        IMessageStreamEnumerable<IInboundEnvelope> stream = sequence.CreateStream<IInboundEnvelope>();
        ScopedService? scopedService2 = null;
        TransactionHandlerConsumerBehavior behavior = new(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>());

        Task processingTask = Task.Run(async () =>
        {
            await foreach (IInboundEnvelope dummy in stream)
            {
                // Just consume the stream
            }
        });

        await behavior.HandleAsync(
            context1,
            async (pipelineContext, _) =>
            {
                pipelineContext.SetSequence(sequence, true);
                pipelineContext.ProcessingTask = processingTask;
                await sequence.AddAsync(pipelineContext.Envelope, true);
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        // The processing of the next message fails, or is canceled by the consumer stop, before it's added to the sequence
        if (isStopCancellation)
            await cancellationTokenSource.CancelAsync();

        Task Act() => behavior.HandleAsync(
            context2,
            (pipelineContext, cancellationToken) =>
            {
                scopedService2 = pipelineContext.ServiceProvider.GetRequiredService<ScopedService>();
                pipelineContext.SetSequence(sequence, false);

                if (isStopCancellation)
                    throw new OperationCanceledException(cancellationToken);

                throw new InvalidOperationException("Processing failed.");
            },
            cancellationTokenSource.Token).AsTask().WaitAsync(Timeout);

        Exception? exception = await Record.ExceptionAsync(Act);

        // The sequence is aborted and its subscribers are awaited before returning. The sequence aborted by the stop is rolled back without
        // stopping the consumer and the exception isn't rethrown, while the error policies stop the consumer otherwise.
        processingTask.IsCompleted.ShouldBeTrue();

        if (isStopCancellation)
        {
            exception.ShouldBeNull();
            sequence.AbortReason.ShouldBe(SequenceAbortReason.ConsumerAborted);
            scopedService2.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
            await context1.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            context1.Consumer.ShouldNotHaveReceivedStopRequest();
        }
        else
        {
            exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Processing failed.");
            sequence.AbortReason.ShouldBe(SequenceAbortReason.Error);
            await context1.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
            context1.Consumer.ShouldHaveReceivedStopRequest(offset1);
        }

        await context1.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    // Not using the ConsumerPipelineContextHelper, since the behavior initializes the transaction manager
    private static ConsumerPipelineContext CreateContext(
        IBrokerMessageIdentifier identifier,
        Func<IAsyncEnumerable<IInboundEnvelope>, Task>? batchSubscriber = null,
        IErrorPolicy? errorPolicy = null,
        IErrorPolicyCallback? callback = null,
        bool useLoggerSubstitute = false,
        IConsumer? consumer = null,
        ISequenceStore? sequenceStore = null,
        IReadOnlyList<IConsumerBehavior>? pipeline = null)
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services =>
        {
            if (useLoggerSubstitute)
                services.AddLoggerSubstitute(LogLevel.Trace);
            else
                services.AddFakeLogger();

            services.AddScoped<ScopedService>();

            SilverbackBuilder silverbackBuilder = services
                .AddSingleton(Substitute.For<IHostApplicationLifetime>())
                .AddSilverback()
                .WithConnectionToMessageBroker();

            if (batchSubscriber != null)
                silverbackBuilder.AddDelegateSubscriber(batchSubscriber);

            if (callback != null)
                silverbackBuilder.AddSingletonErrorPolicyCallback(callback);
        });

        return new ConsumerPipelineContext(
            CreateEnvelope(identifier, errorPolicy),
            consumer ?? RequestHandlingConsumer.CreateSubstitute(),
            sequenceStore ?? Substitute.For<ISequenceStore>(),
            pipeline ?? [],
            serviceProvider);
    }

    // The error handling fails, since the callback invoked when the error policies stop the consumer throws
    private static IStopConsumerErrorPolicyCallback CreateFailingStopCallback()
    {
        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();
        callback.OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>())
            .Returns(Task.FromException(new InvalidOperationException("Callback failed.")));
        return callback;
    }

    // The error handling fails, since the callback invoked by the skip error policy throws
    private static ISkipMessageErrorPolicyCallback CreateFailingSkipCallback()
    {
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback>();
        callback.OnSkippingMessageAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>())
            .Returns(Task.FromException(new InvalidOperationException("Callback failed.")));
        return callback;
    }

    private static void TrackTransactionEvents(ConsumerPipelineContext context, List<string> transactionEvents)
    {
        context.TransactionManager.Committing.AddHandler(_ => TrackTransactionEvent("Committing"));
        context.TransactionManager.Committed.AddHandler(_ => TrackTransactionEvent("Committed"));
        context.TransactionManager.Aborting.AddHandler(_ => TrackTransactionEvent("Aborting"));
        context.TransactionManager.Aborted.AddHandler(_ => TrackTransactionEvent("Aborted"));

        ValueTask TrackTransactionEvent(string transactionEvent)
        {
            lock (transactionEvents)
            {
                transactionEvents.Add(transactionEvent);
            }

            return ValueTask.CompletedTask;
        }
    }

    // The stop requested by the stop error policy cancels the token passed to the pipeline at any time: here it's the earliest one, before
    // the request returns
    private static void StopConsumerOnRequest(ConsumerPipelineContext context, CancellationTokenSource cancellationTokenSource) =>
        ((RequestHandlingConsumer)context.Consumer)
        .When(consumer => consumer.RequestStop(Arg.Any<IBrokerMessageIdentifier?>(), Arg.Any<CancellationToken>()))
        .Do(_ => cancellationTokenSource.Cancel());

    // The awaiter of the sequence runs in the background, tracked by the incarnation of the channel
    private static Task WaitPendingTasksAsync(ConsumerPipelineContext context) =>
        context.Incarnation.Dead.WaitAsync(Timeout);

    private static InboundEnvelope CreateEnvelope(IBrokerMessageIdentifier identifier, IErrorPolicy? errorPolicy = null)
    {
        TestConsumerEndpoint endpoint = errorPolicy == null
            ? TestConsumerEndpoint.GetDefault()
            : (TestConsumerEndpointConfiguration.GetDefault() with { ErrorPolicy = errorPolicy }).GetDefaultEndpoint();

        return new InboundEnvelope(Stream.Null, [], endpoint, Substitute.For<IConsumer>(), identifier);
    }

    // Publish the sequence as the PublisherConsumerBehavior does, to invoke the subscriber like in the actual pipeline
    private static async Task<Task> PublishSequenceAsync(ISequence sequence)
    {
        IStreamPublisher streamPublisher = sequence.Context.ServiceProvider.GetRequiredService<IStreamPublisher>();
        IReadOnlyCollection<Task> processingTasks = await streamPublisher.PublishAsync(sequence.StreamProvider);

        return processingTasks.Single();
    }

    // Resolved from the scope of the context, to check whether the context was disposed
    [SuppressMessage("ReSharper", "ClassNeverInstantiated.Local", Justification = "Resolved from the service provider")]
    private sealed class ScopedService : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class TestSequence : SequenceBase<IInboundEnvelope>
    {
        private readonly TaskCompletionSource _disposedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestSequence(ConsumerPipelineContext context, int totalLength)
            : base("test-sequence", context, enforceTimeout: false, trackIdentifiers: true)
        {
            TotalLength = totalLength;
        }

        public Task DisposedTask => _disposedTaskCompletionSource.Task;

        public Task CompleteFromTestAsync() => CompleteAsync();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (disposing)
                _disposedTaskCompletionSource.TrySetResult();
        }
    }
}
