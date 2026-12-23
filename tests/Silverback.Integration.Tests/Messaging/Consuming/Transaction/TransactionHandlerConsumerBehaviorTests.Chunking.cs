// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Consuming.Transaction;

public partial class TransactionHandlerConsumerBehaviorTests
{
    private readonly ChunkAssemblingConsumer _chunkAssemblingConsumer = RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();

    [Fact]
    public async Task HandleAsync_ShouldAddFirstChunkToIncarnationAndKeepScope_WhenBuffered()
    {
        ConsumerPipelineContext context = CreateChunkContext(1);
        List<string> transactionEvents = [];
        ScopedService? scopedService = null;
        BufferedChunkedMessage? message = null;

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                TrackTransactionEvents(handledContext, transactionEvents);
                scopedService = handledContext.ServiceProvider.GetRequiredService<ScopedService>();
                message = CreateChunkedMessage(handledContext);
                handledContext.BufferedChunk = new BufferedChunk(message, 0, [1]);
                handledContext.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
            });

        message.ShouldNotBeNull();
        message.LastIndex.ShouldBe(0);
        context.Incarnation.ChunkedMessages.Find(message.Key).ShouldBeSameAs(message);
        scopedService.ShouldNotBeNull();
        scopedService.IsDisposed.ShouldBeFalse();
        transactionEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldAddNextChunkAndDisposeItsScope_WhenBuffered()
    {
        ConsumerPipelineContext firstContext = CreateChunkContext(1);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        ConsumerPipelineContext context = CreateChunkContext(2);
        List<string> transactionEvents = [];
        ScopedService? scopedService = null;

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                TrackTransactionEvents(handledContext, transactionEvents);
                scopedService = handledContext.ServiceProvider.GetRequiredService<ScopedService>();
                handledContext.BufferedChunk = new BufferedChunk(message, 1, [2]);
            });

        message.LastIndex.ShouldBe(1);
        scopedService.ShouldNotBeNull();
        scopedService.IsDisposed.ShouldBeTrue();
        transactionEvents.ShouldBeEmpty();
        context.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldLeaveChunkWithoutOutcome_WhenLeftToNextReader()
    {
        ConsumerPipelineContext context = CreateChunkContext(1);
        List<string> transactionEvents = [];
        ScopedService? scopedService = null;

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                TrackTransactionEvents(handledContext, transactionEvents);
                scopedService = handledContext.ServiceProvider.GetRequiredService<ScopedService>();
                handledContext.BufferedChunk = new BufferedChunk();
            });

        context.BufferedChunk.ShouldBe(new BufferedChunk());
        context.Incarnation.ChunkedMessages.IsEmpty.ShouldBeTrue();
        scopedService.ShouldNotBeNull();
        scopedService.IsDisposed.ShouldBeTrue();
        transactionEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldNotAddChunk_WhenDisposingItsScopeFails()
    {
        ConsumerPipelineContext firstContext = CreateChunkContext(1);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        ConsumerPipelineContext context = CreateChunkContext(2, new StopConsumerErrorPolicy());

        await Should.ThrowAsync<InvalidOperationException>(() => HandleChunkAsync(
            context,
            handledContext =>
            {
                IServiceScope serviceScope = Substitute.For<IServiceScope>();
                serviceScope.ServiceProvider.Returns(handledContext.ServiceProvider);
                serviceScope.When(scope => scope.Dispose()).Do(_ => throw new InvalidOperationException("Dispose failed."));
                handledContext.ReplaceServiceScope(serviceScope);
                handledContext.BufferedChunk = new BufferedChunk(message, 1, [2]);
            }));

        message.LastIndex.ShouldBe(0);
        context.BufferedChunk.ShouldBeNull();
    }

    [Fact]
    public async Task HandleAsync_ShouldSkipOnlyChunk_WhenPipelineFailsAfterStagingChunk()
    {
        ConsumerPipelineContext firstContext = CreateChunkContext(1);
        List<string> messageTransactionEvents = [];
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext, messageTransactionEvents);
        ConsumerPipelineContext context = CreateChunkContext(2, new SkipMessageErrorPolicy());
        List<string> transactionEvents = [];

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                TrackTransactionEvents(handledContext, transactionEvents);
                handledContext.BufferedChunk = new BufferedChunk(message, 1, [2]);
                throw new InvalidOperationException("Failed.");
            });

        // The channel acknowledges it, unlike the buffered chunks
        context.BufferedChunk.ShouldBeNull();
        message.LastIndex.ShouldBe(0);
        transactionEvents.ShouldBe(["Aborting", "Aborted"]);
        await _chunkAssemblingConsumer.Received(1).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(new TestOffset("topic", "2"))));
        messageTransactionEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitTransactionOfFirstChunkAndDisposeBothScopes_WhenMessageIsProcessed()
    {
        ConsumerPipelineContext firstContext = CreateChunkContext(1);
        List<string> messageTransactionEvents = [];
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext, messageTransactionEvents);
        ScopedService messageScopedService = firstContext.ServiceProvider.GetRequiredService<ScopedService>();
        ConsumerPipelineContext context = CreateChunkContext(2);
        List<string> transactionEvents = [];
        ScopedService? scopedService = null;

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                TrackTransactionEvents(handledContext, transactionEvents);
                scopedService = handledContext.ServiceProvider.GetRequiredService<ScopedService>();
                AssembleMessage(handledContext, message);
            });

        messageTransactionEvents.ShouldBe(["Committing", "Committed"]);
        messageScopedService.IsDisposed.ShouldBeTrue();
        transactionEvents.ShouldBeEmpty();
        scopedService.ShouldNotBeNull();
        scopedService.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldApplyErrorPoliciesOnceToWholeMessage_WhenProcessingFails()
    {
        IErrorPolicyImplementation errorPolicyImplementation = Substitute.For<IErrorPolicyImplementation>();
        IErrorPolicy errorPolicy = Substitute.For<IErrorPolicy>();
        errorPolicy.Build(Arg.Any<IServiceProvider>()).Returns(errorPolicyImplementation);
        errorPolicyImplementation.CanHandle(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        errorPolicyImplementation.HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        ConsumerPipelineContext firstContext = CreateChunkContext(1, errorPolicy);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        ConsumerPipelineContext context = CreateChunkContext(2, errorPolicy);
        InvalidOperationException exception = new("Failed.");

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                AssembleMessage(handledContext, message);
                throw exception;
            });

        await errorPolicyImplementation.Received(1).HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>());
        await errorPolicyImplementation.Received(1).HandleErrorAsync(firstContext, exception);
    }

    [Fact]
    public async Task HandleAsync_ShouldApplyErrorPoliciesOnceToWholeMessage_WhenCommitFails()
    {
        IErrorPolicyImplementation errorPolicyImplementation = Substitute.For<IErrorPolicyImplementation>();
        IErrorPolicy errorPolicy = Substitute.For<IErrorPolicy>();
        errorPolicy.Build(Arg.Any<IServiceProvider>()).Returns(errorPolicyImplementation);
        errorPolicyImplementation.CanHandle(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        errorPolicyImplementation.HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        ConsumerPipelineContext firstContext = CreateChunkContext(1, errorPolicy);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        InvalidOperationException exception = new("Commit failed.");
        firstContext.TransactionManager.Committing.AddHandler(_ => throw exception);

        await HandleChunkAsync(CreateChunkContext(2, errorPolicy), handledContext => AssembleMessage(handledContext, message));

        await errorPolicyImplementation.Received(1).HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>());
        await errorPolicyImplementation.Received(1).HandleErrorAsync(firstContext, exception);
        await _chunkAssemblingConsumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldRollBackMessageWithoutApplyingErrorPolicies_WhenStopCancelsProcessing()
    {
        IErrorPolicyImplementation errorPolicyImplementation = Substitute.For<IErrorPolicyImplementation>();
        IErrorPolicy errorPolicy = Substitute.For<IErrorPolicy>();
        errorPolicy.Build(Arg.Any<IServiceProvider>()).Returns(errorPolicyImplementation);
        errorPolicyImplementation.CanHandle(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        errorPolicyImplementation.HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>()).Returns(true);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(CreateChunkContext(1, errorPolicy));
        ConsumerPipelineContext context = CreateChunkContext(2, errorPolicy);
        CancellationToken cancellationToken = new(true);

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                AssembleMessage(handledContext, message);
                throw new OperationCanceledException(cancellationToken);
            },
            cancellationToken);

        await errorPolicyImplementation.DidNotReceive().HandleErrorAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<Exception>());
        await context.Consumer.DidNotReceive().CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await context.Consumer.Received(1).RollbackAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
    }

    [Fact]
    public async Task HandleAsync_ShouldRethrowOriginalExceptionAndDisposeLastChunk_WhenFailureOfMessageIsNotHandled()
    {
        ConsumerPipelineContext firstContext = CreateChunkContext(1, new StopConsumerErrorPolicy());
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        ConsumerPipelineContext context = CreateChunkContext(2, new StopConsumerErrorPolicy());
        ScopedService? scopedService = null;
        InvalidOperationException exception = new("Failed.");

        InvalidOperationException thrownException = await Should.ThrowAsync<InvalidOperationException>(() => HandleChunkAsync(
            context,
            handledContext =>
            {
                scopedService = handledContext.ServiceProvider.GetRequiredService<ScopedService>();
                AssembleMessage(handledContext, message);
                throw exception;
            }));

        thrownException.ShouldBeSameAs(exception);
        scopedService.ShouldNotBeNull();
        scopedService.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleAsync_ShouldCommitInExecutionContextOfFirstChunk()
    {
        AsyncLocal<string> asyncLocal = new() { Value = "first chunk" };
        ConsumerPipelineContext firstContext = CreateChunkContext(1);
        BufferedChunkedMessage message = await BufferFirstChunkAsync(firstContext);
        asyncLocal.Value = "last chunk";
        string? value = null;
        firstContext.TransactionManager.Committing.AddHandler(_ =>
        {
            value = asyncLocal.Value;
            return ValueTask.CompletedTask;
        });

        await HandleChunkAsync(CreateChunkContext(2), handledContext => AssembleMessage(handledContext, message));

        value.ShouldBe("first chunk");
        asyncLocal.Value.ShouldBe("last chunk");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_ShouldSkipIncompleteMessageOnlyIfNextOneIsSkipped_WhenCommitIsCumulative(bool isSkipped)
    {
        IConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();
        ConsumerPipelineContext firstContext = CreateContext(new TestOffset("topic", "1"), consumer: consumer);
        firstContext.TransactionManager = new ConsumerTransactionManager(
            firstContext,
            Substitute.For<ISilverbackLogger<ConsumerTransactionManager>>());
        BufferedChunkedMessage message = new(
            new ChunkedMessageKey(firstContext.Envelope.Endpoint.RawName, "key"),
            3,
            firstContext,
            Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, [1]), firstContext.Envelope.BrokerMessageIdentifier);
        ConsumerPipelineContext context = CreateContext(
            new TestOffset("topic", "2"),
            errorPolicy: isSkipped ? new SkipMessageErrorPolicy() : new RetryErrorPolicy(),
            consumer: consumer);
        context.Incarnation.ChunkedMessages.Add(message);

        await HandleChunkAsync(context, _ => throw new InvalidOperationException("Failed."));

        // The received chunks aren't committed before being skipped
        context.Incarnation.ChunkedMessages.IsEmpty.ShouldBe(isSkipped);
        await consumer.Received(isSkipped ? 1 : 0).CommitAsync(Arg.Any<IReadOnlyCollection<IBrokerMessageIdentifier>>());
        await consumer.Received(isSkipped ? 1 : 0).CommitAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Single().Equals(new TestOffset("topic", "2"))));
        await consumer.Received(isSkipped ? 0 : 1).RollbackAsync(
            Arg.Is<IReadOnlyCollection<IBrokerMessageIdentifier>>(identifiers => identifiers.Count == 2));
    }

    private static BufferedChunkedMessage CreateChunkedMessage(ConsumerPipelineContext context) =>
        new(new ChunkedMessageKey("topic", "key"), 2, context, Substitute.For<ISilverbackLogger>());

    private static async Task<BufferedChunkedMessage> BufferFirstChunkAsync(
        ConsumerPipelineContext context,
        List<string>? transactionEvents = null)
    {
        BufferedChunkedMessage? message = null;

        await HandleChunkAsync(
            context,
            handledContext =>
            {
                if (transactionEvents != null)
                    TrackTransactionEvents(handledContext, transactionEvents);

                message = CreateChunkedMessage(handledContext);
                handledContext.BufferedChunk = new BufferedChunk(message, 0, [1]);
            });

        return message.ShouldNotBeNull();
    }

    private static void AssembleMessage(ConsumerPipelineContext context, BufferedChunkedMessage message)
    {
        message.Add(new BufferedChunk(message, 1, [2]), context.Envelope.BrokerMessageIdentifier);
        message.Assemble();
        context.ChunkedMessage = message;
    }

    private static Task HandleChunkAsync(
        ConsumerPipelineContext context,
        Action<ConsumerPipelineContext> handler,
        CancellationToken cancellationToken = default) =>
        new TransactionHandlerConsumerBehavior(Substitute.For<ISilverbackLogger<TransactionHandlerConsumerBehavior>>())
            .HandleAsync(
                context,
                (handledContext, _) =>
                {
                    handler.Invoke(handledContext);
                    return ValueTask.CompletedTask;
                },
                cancellationToken)
            .AsTask()
            .WaitAsync(Timeout, CancellationToken.None);

    private ConsumerPipelineContext CreateChunkContext(int offset, IErrorPolicy? errorPolicy = null) =>
        CreateContext(new TestOffset("topic", $"{offset}"), errorPolicy: errorPolicy, consumer: _chunkAssemblingConsumer);
}
