// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Sequences.Chunking;

public class BufferedChunkedMessageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly LoggerSubstitute<BufferedChunkedMessageTests> _loggerSubstitute = new(LogLevel.Trace);

    private readonly IConsumerTransactionManager _transactionManager = Substitute.For<IConsumerTransactionManager>();

    private readonly ChunkAssemblingConsumer _consumer = RequestHandlingConsumer.CreateSubstitute<ChunkAssemblingConsumer>();

    private readonly ConsumerPipelineContext _context;

    public BufferedChunkedMessageTests()
    {
        _context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: _consumer,
            transactionManager: _transactionManager,
            identifier: new TestOffset("test", "10"));
    }

    [Fact]
    public async Task Assemble_ShouldSetPayloadAndShareOutcome()
    {
        BufferedChunkedMessage message = CreateMessage();
        _context.Envelope.Headers.Add(DefaultMessageHeaders.ChunkIndex, 0);
        _context.Envelope.Headers.Add(DefaultMessageHeaders.ChunksCount, 3);

        message.Add(new BufferedChunk(message, 0, [1, 2]), new TestOffset("test", "10"));
        message.Add(new BufferedChunk(message, 1), new TestOffset("test", "11"));
        message.Add(new BufferedChunk(message, 2, [3]), new TestOffset("test", "12"));
        _context.MessageContext.ShouldBeSameAs(_context);
        _context.ChunkedMessage.ShouldBeNull();
        message.IsComplete.ShouldBeFalse();

        message.Assemble();

        message.IsComplete.ShouldBeTrue();

        (await _context.Envelope.RawMessage.ReadAllAsync()).ShouldBe([1, 2, 3]);
        _context.ChunkedMessage.ShouldBeSameAs(message);
        _consumer.GroupedChunks.Count.ShouldBe(1);
        _consumer.GroupedChunks[0].ShouldBe([new TestOffset("test", "10"), new TestOffset("test", "11"), new TestOffset("test", "12")]);

        // The subscribers still see the headers of the first chunk
        _context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunkIndex).ShouldBe(0);
        _context.Envelope.Headers.GetValue<int>(DefaultMessageHeaders.ChunksCount).ShouldBe(3);
    }

    [Fact]
    public void Add_ShouldStopWaitingForInput()
    {
        BufferedChunkedMessage message = CreateMessage();
        TestOffset[] offsets = [new("test", "10"), new("test", "11"), new("test", "12")];
        offsets.ForEach(offset => _context.Incarnation.Ledger.Add(new BrokerMessage(offset)));

        message.Add(new BufferedChunk(message, 0, [1]), offsets[0]);
        message.Add(new BufferedChunk(message, 1, [2]), offsets[1]);
        message.ShareOutcomeWith(offsets[2]); // Repeated chunk
        _context.ExpectInput();

        _context.Incarnation.Ledger.AreWaitingForInput(offsets).ShouldBeTrue();

        message.Add(new BufferedChunk(message, 2, [3]), new TestOffset("test", "13"));

        _context.Incarnation.Ledger.AreWaitingForInput([offsets[0]]).ShouldBeFalse();

        // The assembled message can start a sequence, which shares its transaction
        _context.ExpectInput();

        _context.Incarnation.Ledger.AreWaitingForInput(offsets).ShouldBeTrue();
    }

    [Fact]
    public async Task Reserve_ShouldKeepContent()
    {
        BufferedChunkedMessage message = CreateMessage();
        message.Add(new BufferedChunk(message, 0, [1, 2]), new TestOffset("test", "10"));

        message.Reserve(1000);
        message.Add(new BufferedChunk(message, 1, [3]), new TestOffset("test", "11"));
        message.Assemble();

        (await _context.Envelope.RawMessage.ReadAllAsync()).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task Reserve_ShouldFailAndKeepContent_WhenMessageIsTooLarge()
    {
        BufferedChunkedMessage message = CreateMessage();
        message.Add(new BufferedChunk(message, 0, [1, 2]), new TestOffset("test", "10"));

        Should.Throw<Exception>(() => message.Reserve(int.MaxValue));

        message.Assemble();

        (await _context.Envelope.RawMessage.ReadAllAsync()).ShouldBe([1, 2]);
    }

    [Fact]
    public void Reserve_ShouldReserveIdentifier()
    {
        BufferedChunkedMessage message = CreateMessage();
        List<IBrokerMessageIdentifier> identifiers = message.BrokerMessageIdentifiers.ShouldBeOfType<List<IBrokerMessageIdentifier>>();

        do
        {
            message.Add(new BufferedChunk(message), new TestOffset("test", "10"));
        }
        while (identifiers.Count < identifiers.Capacity);

        message.Reserve(0);

        identifiers.Capacity.ShouldBeGreaterThan(identifiers.Count);
    }

    [Fact]
    public async Task Add_ShouldIgnorePayloadAndKeepWaitedTime_WhenLastChunkIsRepeated()
    {
        BufferedChunkedMessage message = CreateMessage();
        TimeSpan timeout = message.RemainingTime;
        timeout.ShouldBeGreaterThan(TimeSpan.FromMinutes(1));
        message.LastIndex.ShouldBe(-1);

        message.Add(new BufferedChunk(message, 0, [1]), new TestOffset("test", "10"));
        message.ReduceRemainingTime(TimeSpan.FromMinutes(1));
        message.Add(new BufferedChunk(message, 1, [2]), new TestOffset("test", "11"));
        message.RemainingTime.ShouldBe(timeout);

        message.ReduceRemainingTime(TimeSpan.FromMinutes(1));
        message.Add(new BufferedChunk(message, 1, [9]), new TestOffset("test", "12"));

        message.RemainingTime.ShouldBe(timeout - TimeSpan.FromMinutes(1));
        message.LastIndex.ShouldBe(1);
        message.Assemble();
        (await _context.Envelope.RawMessage.ReadAllAsync()).ShouldBe([1, 2]);
        _consumer.GroupedChunks.Single().Count.ShouldBe(3);
    }

    // The missing chunks can't be received in the meantime
    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The function must return the current value")]
    public void ReduceRemainingTime_ShouldStartOverOnceElapsed_WhenInputIsPaused()
    {
        bool isInputPaused = true;
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: _consumer,
            identifier: new TestOffset("test", "10"),
            sequenceStore: new SequenceStore(new SilverbackLoggerSubstitute<SequenceStore>())
            {
                Incarnation = new ChannelIncarnation(
                    _consumer,
                    CancellationToken.None,
                    isInputPaused: identifier => isInputPaused && identifier.Equals(new TestOffset("test", "10")))
            });
        BufferedChunkedMessage message = new(new ChunkedMessageKey("test", "key"), 3, context, Substitute.For<ISilverbackLogger>());
        TimeSpan timeout = message.RemainingTime;

        message.ReduceRemainingTime(timeout / 2);
        message.RemainingTime.ShouldBe(timeout / 2);

        message.ReduceRemainingTime(timeout / 2);
        message.RemainingTime.ShouldBe(timeout);

        isInputPaused = false;
        message.ReduceRemainingTime(timeout);
        message.RemainingTime.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void ShareOutcomeWith_ShouldAddIdentifierOnly()
    {
        BufferedChunkedMessage message = CreateMessage();
        message.Add(new BufferedChunk(message, 0, [1]), new TestOffset("a", "1"));

        message.ShareOutcomeWith(new TestOffset("a", "2"));

        message.LastIndex.ShouldBe(0);
        message.BrokerMessageIdentifiers.ShouldBe([new TestOffset("a", "1"), new TestOffset("a", "2")]);
    }

    [Fact]
    public void ShareOutcomeWith_ShouldJoinTransactionOfMessage()
    {
        TestOffset[] identifiers = [new("test", "10"), new("test", "11"), new("test", "12")];
        BufferedChunkedMessage message = CreateMessage();

        foreach (TestOffset identifier in identifiers)
        {
            _context.Incarnation.Ledger.Add(new BrokerMessage(identifier));
        }

        message.Add(new BufferedChunk(message, 0, [1]), identifiers[0]);
        message.Add(new BufferedChunk(message, 1, [2]), identifiers[1]);
        message.ShareOutcomeWith(identifiers[2]);

        _context.DeliveryTransaction.Deliveries.Select(delivery => delivery.Message.Identifier).ShouldBe(identifiers);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task SkipAsync_ShouldReportSkippedBeforeRollingBack_WhenCommitIsCumulative(bool isCommitCumulative, bool isEnding)
    {
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: isCommitCumulative ? RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>() : _consumer,
            transactionManager: _transactionManager);
        context.Incarnation.ReadCancellationToken = new CancellationToken(isEnding);
        BufferedChunkedMessage message = new(new ChunkedMessageKey("test", "key"), 3, context, Substitute.For<ISilverbackLogger>());
        message.Add(new BufferedChunk(message, 0, [1]), new TestOffset("a", "1"));
        DeliveryOutcome? outcome = null;
        _transactionManager.RollbackAsync(null, true).Returns(_ =>
        {
            outcome = context.DeliveryTransaction.Outcome;
            return Task.FromResult(true);
        });

        await message.SkipAsync().WaitAsync(Timeout);

        // Otherwise it's reported by the transaction manager
        outcome.ShouldBe(isCommitCumulative ? DeliveryOutcome.Skipped : null);
    }

    [Fact]
    public async Task SkipAsync_ShouldLogWithoutStoppingConsumer_WhenCommitFailsButIsCumulative()
    {
        CumulativeChunkAssemblingConsumer consumer = RequestHandlingConsumer.CreateSubstitute<CumulativeChunkAssemblingConsumer>();
        ConsumerPipelineContext context = ConsumerPipelineContextHelper.CreateSubstitute(
            consumer: consumer,
            transactionManager: _transactionManager);
        BufferedChunkedMessage message = new(
            new ChunkedMessageKey("test", "key"),
            3,
            context,
            new SilverbackLogger<BufferedChunkedMessageTests>(new MappedLevelsLogger<BufferedChunkedMessageTests>([], _loggerSubstitute)));
        message.Add(new BufferedChunk(message, 0, [1]), new TestOffset("a", "1"));
        _transactionManager.RollbackAsync(null, true).Returns(Task.FromException<bool>(new InvalidOperationException("Commit failed.")));

        await message.SkipAsync().WaitAsync(Timeout);

        // The chunks are committed by the next message
        _loggerSubstitute.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1085);
        context.Incarnation.IsStopRequested.ShouldBeFalse();
    }

    [Theory]
    [InlineData(3, 1, false, false)]
    [InlineData(3, 2, false, true)]
    [InlineData(3, 1, true, true)]
    [InlineData(null, 2, false, false)]
    [InlineData(null, 2, true, true)]
    public void IsCompletedBy_ShouldCheckHeaderAndCount(int? chunksCount, int index, bool isLast, bool expectedResult) =>
        CreateMessage(chunksCount).IsCompletedBy(index, new ChunkHeaders(index, null, isLast)).ShouldBe(expectedResult);

    [Fact]
    public async Task SkipAsync_ShouldCommitAllChunksAndLogWarning()
    {
        BufferedChunkedMessage message = CreateMessage();
        message.Add(new BufferedChunk(message, 0, [1]), new TestOffset("test", "10"));
        message.Add(new BufferedChunk(message, 1, [2]), new TestOffset("test", "11"));
        _transactionManager.RollbackAsync(null, true).Returns(_ =>
        {
            _consumer.GroupedChunks.Count.ShouldBe(1);
            return Task.FromResult(true);
        });

        await message.SkipAsync().WaitAsync(Timeout);

        await _transactionManager.Received(1).RollbackAsync(null, true);
        _consumer.GroupedChunks.Single().Count.ShouldBe(2);
        _consumer.ShouldNotHaveReceivedStopRequest();
        IsDisposed(_context).ShouldBeTrue();
        _loggerSubstitute.Received(
            LogLevel.Warning,
            null,
            "Skipped incomplete chunked message | LastChunkIndex: 1, EndpointName: test, BrokerMessageId: 10",
            1083,
            expectedCount: 1);
    }

    [Fact]
    public async Task SkipAsync_ShouldLogAndRequestStop_WhenCommitFails()
    {
        BufferedChunkedMessage message = CreateMessage();
        _transactionManager.RollbackAsync(null, true).Returns(Task.FromException<bool>(new InvalidOperationException("Commit failed.")));

        await message.SkipAsync().WaitAsync(Timeout);

        _consumer.ShouldHaveReceivedStopRequest(new TestOffset("test", "10"));
        IsDisposed(_context).ShouldBeTrue();
        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred discarding incomplete chunked message | EndpointName: test, BrokerMessageId: 10",
            1085);
    }

    [Fact]
    public async Task SkipAsync_ShouldLogAndRequestStop_WhenDisposingScopeFails()
    {
        BufferedChunkedMessage message = CreateMessage();
        _transactionManager.RollbackAsync(null, true).Returns(Task.FromResult(true));
        ReplaceServiceScopeWithFailingOne();

        await message.SkipAsync().WaitAsync(Timeout);

        await _transactionManager.Received(1).RollbackAsync(null, true);
        _consumer.ShouldHaveReceivedStopRequest(new TestOffset("test", "10"));
        _loggerSubstitute.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1085);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortAsync_ShouldRollbackWithoutStoppingConsumer(bool isFailing)
    {
        BufferedChunkedMessage message = CreateMessage();
        _transactionManager.RollbackAsync(null, false, false, false).Returns(
            isFailing ? Task.FromException<bool>(new InvalidOperationException("Rollback failed.")) : Task.FromResult(true));

        await message.AbortAsync().WaitAsync(Timeout);

        await _transactionManager.Received(1).RollbackAsync(null, false, false, false);
        _consumer.ShouldNotHaveReceivedStopRequest();
        IsDisposed(_context).ShouldBeTrue();
        _loggerSubstitute.DidNotReceive(LogLevel.Warning, null);

        if (isFailing)
            _loggerSubstitute.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1085);
        else
            _loggerSubstitute.DidNotReceive(LogLevel.Error, typeof(InvalidOperationException), null, 1085);
    }

    [Fact]
    public async Task AbortAsync_ShouldLogWithoutStoppingConsumer_WhenDisposingScopeFails()
    {
        BufferedChunkedMessage message = CreateMessage();
        _transactionManager.RollbackAsync(null, false, false, false).Returns(Task.FromResult(true));
        ReplaceServiceScopeWithFailingOne();

        await message.AbortAsync().WaitAsync(Timeout);

        await _transactionManager.Received(1).RollbackAsync(null, false, false, false);
        _consumer.ShouldNotHaveReceivedStopRequest();
        _loggerSubstitute.Received(LogLevel.Error, typeof(InvalidOperationException), null, 1085);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SkipOrAbortAsync_ShouldRollbackInExecutionContextOfFirstChunk(bool isSkipping)
    {
        AsyncLocal<string> asyncLocal = new() { Value = "first chunk" };
        BufferedChunkedMessage message = CreateMessage();
        asyncLocal.Value = "other message";
        List<string?> values = [];
        _transactionManager.RollbackAsync(Arg.Any<Exception?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(_ =>
        {
            values.Add(asyncLocal.Value);
            return Task.FromResult(true);
        });

        await (isSkipping ? message.SkipAsync() : message.AbortAsync()).WaitAsync(Timeout);

        values.ShouldBe(["first chunk"]);
        asyncLocal.Value.ShouldBe("other message");
    }

    [Fact]
    public async Task RunAsync_ShouldRestoreExecutionContextOfFirstChunk()
    {
        AsyncLocal<string> asyncLocal = new() { Value = "first chunk" };
        BufferedChunkedMessage message = CreateMessage();
        asyncLocal.Value = "last chunk";
        List<string?> values = [];

        await message.RunAsync(async () =>
        {
            values.Add(asyncLocal.Value);
            await Task.Yield();
            values.Add(asyncLocal.Value);
        }).WaitAsync(Timeout);

        values.ShouldBe(["first chunk", "first chunk"]);
        asyncLocal.Value.ShouldBe("last chunk");
    }

    [Fact]
    public async Task RunAsync_ShouldRunInCurrentExecutionContext_WhenFlowWasSuppressed()
    {
        AsyncLocal<string> asyncLocal = new() { Value = "current" };
        BufferedChunkedMessage message;

        using (ExecutionContext.SuppressFlow())
        {
            message = CreateMessage();
        }

        string? value = null;

        await message.RunAsync(() =>
        {
            value = asyncLocal.Value;
            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        value.ShouldBe("current");
    }

    private static bool IsDisposed(ConsumerPipelineContext context)
    {
        try
        {
            context.LeaseServiceScope();
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private void ReplaceServiceScopeWithFailingOne()
    {
        IServiceScope serviceScope = Substitute.For<IServiceScope>();
        serviceScope.ServiceProvider.Returns(_context.ServiceProvider);
        serviceScope.When(scope => scope.Dispose()).Do(_ => throw new InvalidOperationException("Dispose failed."));

        _context.ReplaceServiceScope(serviceScope);
    }

    private BufferedChunkedMessage CreateMessage(int? chunksCount = 3) =>
        new(
            new ChunkedMessageKey("test", "key"),
            chunksCount,
            _context,
            new SilverbackLogger<BufferedChunkedMessageTests>(new MappedLevelsLogger<BufferedChunkedMessageTests>([], _loggerSubstitute)));
}
