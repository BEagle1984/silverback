// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Tests.Integration.Kafka.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConfluentProducerWrapperTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly TopicPartition TopicPartition = new("topic", Partition.Any);

    private readonly IConfluentProducerBuilder _producerBuilder = Substitute.For<IConfluentProducerBuilder>();

    private readonly IProducer<byte[]?, byte[]?> _confluentProducer1 = Substitute.For<IProducer<byte[]?, byte[]?>>();

    private readonly IProducer<byte[]?, byte[]?> _confluentProducer2 = Substitute.For<IProducer<byte[]?, byte[]?>>();

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    private readonly SilverbackLoggerSubstitute<ConfluentProducerWrapper> _logger = new();

    public ConfluentProducerWrapperTests()
    {
        _producerBuilder.SetConfiguration(Arg.Any<ProducerConfig>()).Returns(_producerBuilder);
        _producerBuilder.SetStatisticsHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, string>>()).Returns(_producerBuilder);
        _producerBuilder.SetErrorHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, Error>>()).Returns(_producerBuilder);
        _producerBuilder.SetLogHandler(Arg.Any<Action<IProducer<byte[]?, byte[]?>, LogMessage>>()).Returns(_producerBuilder);
        _producerBuilder.Build().Returns(_confluentProducer1, _confluentProducer2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisposeProducer_WhenInitializedAndDisconnectingHandlersFail()
    {
        await using ConfluentProducerWrapper producer = new("test", _producerBuilder, new KafkaProducerConfiguration(), _callbacksInvoker, TimeProvider.System, _logger);
        int initializedCount = 0;
        int disconnectingCount = 0;

        producer.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 1
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        producer.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) == 1
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);

        await Should.ThrowAsync<InvalidOperationException>(() => producer.ConnectAsync().AsTask());
        producer.Status.ShouldBe(ClientStatus.Disconnected);
        _confluentProducer1.Received(1).Dispose();

        await producer.ConnectAsync();

        _confluentProducer1.Received(1).Dispose();
        _confluentProducer2.DidNotReceive().Dispose();
        _producerBuilder.Received(2).Build();
    }

    [Fact]
    public async Task ProduceAsync_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        ReportDeliveriesSynchronously(_confluentProducer1, CreateFatalError());
        ReportDeliveriesSynchronously(_confluentProducer2);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        (await act.ShouldThrowAsync<KafkaException>()).Error.IsFatal.ShouldBeTrue();
        _confluentProducer1.Received(1).Dispose();

        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    [Fact]
    public async Task ProduceAsync_ShouldRecreateProducerWithoutCallerExecutionContext_WhenFatalErrorOccurs()
    {
        ReportDeliveriesSynchronously(_confluentProducer1, CreateFatalError());
        ReportDeliveriesSynchronously(_confluentProducer2);
        List<bool> isFlowSuppressedOnBuild = [];
        _producerBuilder.Build().Returns(
            _ =>
            {
                isFlowSuppressedOnBuild.Add(ExecutionContext.IsFlowSuppressed());
                return _confluentProducer1;
            },
            _ =>
            {
                isFlowSuppressedOnBuild.Add(ExecutionContext.IsFlowSuppressed());
                return _confluentProducer2;
            });
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        await act.ShouldThrowAsync<KafkaException>();
        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        isFlowSuppressedOnBuild.ShouldBe([true, true]);
        ExecutionContext.IsFlowSuppressed().ShouldBeFalse();
    }

    [Fact]
    public async Task ProduceAsync_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        ReportDeliveriesSynchronously(_confluentProducer1, new Error(ErrorCode.MsgSizeTooLarge));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        (await act.ShouldThrowAsync<ProduceException<byte[]?, byte[]?>>()).Error.Code.ShouldBe(ErrorCode.MsgSizeTooLarge);
        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
        _confluentProducer1.Received(2).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    [Fact]
    public async Task ProduceAsync_ShouldNotDisposeRecreatedProducer_WhenPendingProduceOfDisposedProducerFails()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = [];
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(call =>
            {
                if (confluentDeliveryHandlers.Count == 1)
                    throw CreateFatalException();

                confluentDeliveryHandlers.Add(call.Arg<Action<DeliveryReport<byte[]?, byte[]?>>>());
            });
        ReportDeliveriesSynchronously(_confluentProducer2);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Task<DeliveryResult<byte[]?, byte[]?>> pendingProduceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);
        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        await act.ShouldThrowAsync<KafkaException>();
        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        confluentDeliveryHandlers.Single().Invoke(CreateDeliveryReport(CreateFatalError()));

        // The pending produce was already failed when the producer was disposed
        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            pendingProduceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        _confluentProducer1.Received(1).Dispose();
        _confluentProducer2.DidNotReceive().Dispose();
        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(2).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    [Fact]
    public async Task Produce_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { });

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.Received(1).Dispose();

        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { });

        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    [Fact]
    public async Task Produce_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(new KafkaException(ErrorCode.Local_QueueFull));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { });

        act.ShouldThrow<KafkaException>();

        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task BeginTransaction_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.BeginTransaction())
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        producer.InitTransactions();
        Action act = producer.BeginTransaction;

        act.ShouldThrow<KafkaException>();

        producer.BeginTransaction();

        _confluentProducer1.Received(1).Dispose();
        _confluentProducer2.Received(1).InitTransactions(Arg.Any<TimeSpan>());
        _confluentProducer2.Received(1).BeginTransaction();
    }

    [Fact]
    public async Task BeginTransaction_ShouldInitTransactions_WhenReconnected()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        producer.InitTransactions();
        producer.BeginTransaction();

        await producer.DisconnectAsync();
        await producer.ConnectAsync();
        producer.BeginTransaction();

        _confluentProducer1.Received(1).InitTransactions(Arg.Any<TimeSpan>());
        _confluentProducer2.Received(1).InitTransactions(Arg.Any<TimeSpan>());
        _confluentProducer2.Received(1).BeginTransaction();
    }

    [Fact]
    public async Task InitTransactions_ShouldInitTransactionsOnce()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        producer.InitTransactions();
        producer.InitTransactions();
        producer.BeginTransaction();

        _confluentProducer1.Received(1).InitTransactions(Arg.Any<TimeSpan>());
    }

    [Fact]
    public async Task InitTransactions_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.InitTransactions(Arg.Any<TimeSpan>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.InitTransactions;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.Received(1).Dispose();
        _logger.DidNotReceive(LogLevel.Trace, null, eventId: 2070);

        producer.InitTransactions();

        _confluentProducer2.Received(1).InitTransactions(TimeSpan.FromSeconds(30));
        _logger.Received(LogLevel.Trace, null, eventId: 2070);
    }

    [Fact]
    public async Task InitTransactions_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.InitTransactions(Arg.Any<TimeSpan>()))
            .Throw(new KafkaException(ErrorCode.Local_TimedOut));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.InitTransactions;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task CommitTransaction_ShouldCommitWithConfiguredTimeoutAndLog()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                TransactionalId = "transactional-id",
                TransactionCommitTimeout = TimeSpan.FromSeconds(42)
            });

        producer.CommitTransaction();

        _confluentProducer1.Received(1).CommitTransaction(TimeSpan.FromSeconds(42));
        _logger.Received(
            LogLevel.Information,
            null,
            "Transaction committed | ProducerName: test, TransactionalId: transactional-id",
            2072);
    }

    [Fact]
    public async Task CommitTransaction_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.CommitTransaction(Arg.Any<TimeSpan>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.CommitTransaction;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.Received(1).Dispose();
        _logger.DidNotReceive(LogLevel.Information, null, eventId: 2072);

        producer.CommitTransaction();

        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).CommitTransaction(Arg.Any<TimeSpan>());
    }

    [Fact]
    public async Task CommitTransaction_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.CommitTransaction(Arg.Any<TimeSpan>()))
            .Throw(new KafkaException(ErrorCode.Local_TimedOut));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.CommitTransaction;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task AbortTransaction_ShouldAbortWithConfiguredTimeoutAndLog()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                TransactionalId = "transactional-id",
                TransactionAbortTimeout = TimeSpan.FromSeconds(42)
            });

        producer.AbortTransaction();

        _confluentProducer1.Received(1).AbortTransaction(TimeSpan.FromSeconds(42));
        _logger.Received(
            LogLevel.Information,
            null,
            "Transaction aborted | ProducerName: test, TransactionalId: transactional-id",
            2073);
    }

    [Fact]
    public async Task AbortTransaction_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.AbortTransaction(Arg.Any<TimeSpan>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.AbortTransaction;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.Received(1).Dispose();
        _logger.DidNotReceive(LogLevel.Information, null, eventId: 2073);

        producer.AbortTransaction();

        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).AbortTransaction(Arg.Any<TimeSpan>());
    }

    [Fact]
    public async Task AbortTransaction_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.AbortTransaction(Arg.Any<TimeSpan>()))
            .Throw(new KafkaException(ErrorCode.Local_TimedOut));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = producer.AbortTransaction;

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task SendOffsetsToTransaction_ShouldSendOffsetsWithConfiguredTimeoutAndLogEachOffset()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                TransactionalId = "transactional-id",
                SendOffsetToTransactionTimeout = TimeSpan.FromSeconds(42)
            });
        TopicPartitionOffset[] offsets = [new("topic1", 0, 1), new("topic2", 3, 4)];
        IConsumerGroupMetadata groupMetadata = Substitute.For<IConsumerGroupMetadata>();

        producer.SendOffsetsToTransaction(offsets, groupMetadata);

        _confluentProducer1.Received(1).SendOffsetsToTransaction(offsets, groupMetadata, TimeSpan.FromSeconds(42));
        _logger.Received(
            LogLevel.Debug,
            null,
            "Offset topic1[0]@1 sent to transaction | ProducerName: test, TransactionalId: transactional-id",
            2074);
        _logger.Received(
            LogLevel.Debug,
            null,
            "Offset topic2[3]@4 sent to transaction | ProducerName: test, TransactionalId: transactional-id",
            2074);
    }

    [Fact]
    public async Task SendOffsetsToTransaction_ShouldRecreateProducer_WhenFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.SendOffsetsToTransaction(
                Arg.Any<IEnumerable<TopicPartitionOffset>>(),
                Arg.Any<IConsumerGroupMetadata>(),
                Arg.Any<TimeSpan>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        TopicPartitionOffset[] offsets = [new("topic1", 0, 1)];
        IConsumerGroupMetadata groupMetadata = Substitute.For<IConsumerGroupMetadata>();

        Action act = () => producer.SendOffsetsToTransaction(offsets, groupMetadata);

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.Received(1).Dispose();
        _logger.DidNotReceive(LogLevel.Debug, null, eventId: 2074);

        producer.SendOffsetsToTransaction(offsets, groupMetadata);

        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).SendOffsetsToTransaction(offsets, groupMetadata, Arg.Any<TimeSpan>());
    }

    [Fact]
    public async Task SendOffsetsToTransaction_ShouldNotDisposeProducer_WhenNonFatalErrorOccurs()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.SendOffsetsToTransaction(
                Arg.Any<IEnumerable<TopicPartitionOffset>>(),
                Arg.Any<IConsumerGroupMetadata>(),
                Arg.Any<TimeSpan>()))
            .Throw(new KafkaException(ErrorCode.Local_TimedOut));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = () => producer.SendOffsetsToTransaction([new TopicPartitionOffset("topic1", 0, 1)], Substitute.For<IConsumerGroupMetadata>());

        act.ShouldThrow<KafkaException>();
        _confluentProducer1.DidNotReceive().Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task Produce_ShouldThrow_WhenNotConnected()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        await producer.DisconnectAsync();

        Action act = () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { });

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The producer is not connected.");
        _confluentProducer1.DidNotReceive().Produce(
            Arg.Any<TopicPartition>(),
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task Produce_ShouldThrowWithoutRecreatingProducer_WhenDisconnectingWhileWaitingForRecreatedProducer()
    {
        TaskCompletionSource buildStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseBuild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _producerBuilder.Build().Returns(
            _ => _confluentProducer1,
            _ =>
            {
                buildStarted.TrySetResult();
                releaseBuild.Task.Wait(Timeout);
                return _confluentProducer2;
            });
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(CreateFatalException());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        Should.Throw<KafkaException>(() => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { }));

        // A first call recreates the producer disposed after the fatal error, holding the lock
        Task recreatingProduceTask = Task.Run(() => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { }));
        await buildStarted.Task.WaitAsync(Timeout);

        // A second call, still seeing the producer connected, waits for the lock
        Exception? waitingProduceException = null;
        Thread waitingProduceThread = new(() => waitingProduceException = Record.Exception(
            () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => { })));
        waitingProduceThread.Start();
        SpinWait.SpinUntil(() => (waitingProduceThread.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout).ShouldBeTrue();

        // The disconnect starts before the lock is released
        Task disconnectTask = Task.Run(() => producer.DisconnectAsync().AsTask());
        await AsyncTestingUtil.WaitAsync(() => producer.Status == ClientStatus.Disconnecting, Timeout);
        producer.Status.ShouldBe(ClientStatus.Disconnecting);

        releaseBuild.SetResult();
        waitingProduceThread.Join(Timeout).ShouldBeTrue();
        await Task.WhenAll(recreatingProduceTask, disconnectTask).WaitAsync(Timeout);

        waitingProduceException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("The producer is not connected.");
        _producerBuilder.Received(2).Build();
        _confluentProducer2.Received(1).Produce(
            Arg.Any<TopicPartition>(),
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    // The flush waits for the handler
    [Fact]
    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "The delivery handlers are synchronous")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handlers complete before the disposal")]
    public async Task DisconnectAsync_ShouldNotWaitForItself_WhenCalledByDeliveryHandler()
    {
        await using ConfluentProducerWrapper producer = new(
            "test",
            _producerBuilder,
            new KafkaProducerConfiguration(),
            _callbacksInvoker,
            TimeProvider.System,
            _logger);
        await producer.ConnectAsync();
        List<Action<DeliveryReport<byte[]?, byte[]?>>> deliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.Disconnecting.AddHandler(_ =>
        {
            disconnecting.SetResult();

            return ValueTask.CompletedTask;
        });
        bool? isReturned = null;
        producer.Produce(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            _ => isReturned = producer.DisconnectAsync().AsTask().Wait(Timeout));

        // Like librdkafka, which calls the delivery handler on another thread
        Task reporting = Task.Run(() => deliveryHandlers.Single().Invoke(CreateDeliveryReport()));
        _confluentProducer1.Flush(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            reporting.WaitAsync(Timeout).GetAwaiter().GetResult();

            return 0;
        });

        await disconnecting.Task.WaitAsync(Timeout);
        await producer.DisconnectAsync().AsTask().WaitAsync(Timeout);

        isReturned.ShouldBe(true);
        producer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotFlushDisposedProducer_WhenDisposedAfterFatalError()
    {
        ReportDeliveriesSynchronously(_confluentProducer1, CreateFatalError());
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        await Should.ThrowAsync<KafkaException>(() => producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None));

        await producer.DisconnectAsync();

        producer.Status.ShouldBe(ClientStatus.Disconnected);
        _confluentProducer1.DidNotReceive().Flush(Arg.Any<TimeSpan>());
        _confluentProducer1.DidNotReceive().Flush(Arg.Any<CancellationToken>());
        _confluentProducer1.Received(1).Dispose();
        _producerBuilder.Received(1).Build();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFlushWithFlushTimeoutAndDisposeProducer()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                FlushTimeout = TimeSpan.FromSeconds(42)
            });

        await producer.DisconnectAsync();

        producer.Status.ShouldBe(ClientStatus.Disconnected);
        Received.InOrder(() =>
        {
            _confluentProducer1.Flush(TimeSpan.FromSeconds(42));
            _confluentProducer1.Dispose();
        });
        _confluentProducer1.DidNotReceive().Flush(Arg.Any<CancellationToken>());
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFailPendingDeliveriesAndLog_WhenFlushTimesOut()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        _confluentProducer1.Flush(Arg.Any<TimeSpan>()).Returns(2);
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        byte[] key = [1, 2, 3];

        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?> { Key = key }, deliveryReports.Add);
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?> { Key = key },
            CancellationToken.None);
        await producer.DisconnectAsync();

        DeliveryReport<byte[]?, byte[]?> deliveryReport = await deliveryReports.WaitForSingleAsync();
        deliveryReport.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        deliveryReport.Error.IsFatal.ShouldBeFalse();
        deliveryReport.Status.ShouldBe(PersistenceStatus.PossiblyPersisted);
        deliveryReport.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(TopicPartition, Offset.Unset));
        deliveryReport.Message.Key.ShouldBe(key);
        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            produceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        exception.DeliveryResult.Status.ShouldBe(PersistenceStatus.PossiblyPersisted);
        exception.DeliveryResult.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(TopicPartition, Offset.Unset));
        exception.DeliveryResult.Message.Key.ShouldBe(key);
        confluentDeliveryHandlers.Count.ShouldBe(2);
        _confluentProducer1.Received(1).Dispose();
        _logger.Received(
            LogLevel.Warning,
            null,
            "2 pending messages weren't acknowledged within 00:00:30 | ProducerName: test",
            2023);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotFailCompletedDeliveries()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        DeliveryReportsCollector deliveryReports = new();
        DeliveryReport<byte[]?, byte[]?> deliveryReport = CreateDeliveryReport();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add);
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);

        // The delivery reports complete the deliveries synchronously, before the flush returns
        confluentDeliveryHandlers[0].Invoke(CreateDeliveryReport());
        confluentDeliveryHandlers[1].Invoke(deliveryReport);
        await producer.DisconnectAsync();

        (await produceTask.WaitAsync(Timeout)).ShouldBeSameAs(deliveryReport);
        deliveryReports.Reports.ShouldHaveSingleItem().Error.IsError.ShouldBeFalse();
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotLog_WhenFlushTimesOutButNoDeliveryIsPending()
    {
        _confluentProducer1.Flush(Arg.Any<TimeSpan>()).Returns(3);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        await producer.DisconnectAsync();

        _confluentProducer1.Received(1).Dispose();
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogQueuedMessages_WhenFlushTimesOutAndDeliveryReportsAreDisabled()
    {
        _confluentProducer1
            .ProduceAsync(Arg.Any<TopicPartition>(), Arg.Any<Message<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DeliveryResult<byte[]?, byte[]?>()));
        _confluentProducer1.Flush(Arg.Any<TimeSpan>()).Returns(3);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                EnableDeliveryReports = false
            });
        await producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        await producer.DisconnectAsync();

        _confluentProducer1.Received(1).Dispose();
        _logger.Received(
            LogLevel.Warning,
            null,
            "3 pending messages weren't acknowledged within 00:00:30 | ProducerName: test",
            2023);
    }

    [Fact]
    public async Task Produce_ShouldIgnoreDeliveryReport_WhenDeliveryAlreadyFailed()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add);
        await producer.DisconnectAsync();
        await deliveryReports.WaitForSingleAsync();

        confluentDeliveryHandlers.Single().Invoke(CreateDeliveryReport());

        deliveryReports.Reports.ShouldHaveSingleItem().Error.Code.ShouldBe(ErrorCode.Local_Destroy);
    }

    [Fact]
    public async Task ProduceAsync_ShouldIgnoreDeliveryReport_WhenDeliveryAlreadyFailed()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);
        await producer.DisconnectAsync();
        await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(produceTask.WaitAsync(Timeout));

        confluentDeliveryHandlers.Single().Invoke(CreateDeliveryReport());

        produceTask.IsFaulted.ShouldBeTrue();
        produceTask.Exception!.InnerException.ShouldBeOfType<ProduceException<byte[]?, byte[]?>>()
            .Error.Code.ShouldBe(ErrorCode.Local_Destroy);
    }

    [Fact]
    public async Task ProduceAsync_ShouldReturnDeliveryResult_WhenDeliveryIsReported()
    {
        DeliveryReport<byte[]?, byte[]?> deliveryReport = CreateDeliveryReport();
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(call => Task.Run(() => call.Arg<Action<DeliveryReport<byte[]?, byte[]?>>>().Invoke(deliveryReport)));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        Message<byte[]?, byte[]?> message = new() { Key = [1, 2, 3] };

        DeliveryResult<byte[]?, byte[]?> result = await producer.ProduceAsync(TopicPartition, message, CancellationToken.None)
            .WaitAsync(Timeout);

        result.ShouldBeSameAs(deliveryReport);
        _confluentProducer1.Received(1).Produce(TopicPartition, message, Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    [Fact]
    public async Task ProduceAsync_ShouldReturnConfluentProduceAsyncResult_WhenDeliveryReportsAreDisabled()
    {
        DeliveryResult<byte[]?, byte[]?> deliveryResult = new();
        _confluentProducer1
            .ProduceAsync(Arg.Any<TopicPartition>(), Arg.Any<Message<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(deliveryResult));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                EnableDeliveryReports = false
            });

        DeliveryResult<byte[]?, byte[]?> result = await producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);
        await producer.DisconnectAsync();

        result.ShouldBeSameAs(deliveryResult);
        _confluentProducer1.DidNotReceive().Produce(
            Arg.Any<TopicPartition>(),
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task Produce_ShouldProduceWithoutHandlerAndReportRightAway_WhenDeliveryReportsAreDisabled()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                EnableDeliveryReports = false
            });
        Message<byte[]?, byte[]?> message = new() { Key = [1, 2, 3] };
        DeliveryReport<byte[]?, byte[]?>? deliveryReport = null;

        producer.Produce(TopicPartition, message, report => deliveryReport = report);

        _confluentProducer1.Received(1).Produce(TopicPartition, message);
        deliveryReport.ShouldNotBeNull();
        deliveryReport.Error.IsError.ShouldBeFalse();
        deliveryReport.Status.ShouldBe(PersistenceStatus.NotPersisted);
        deliveryReport.TopicPartitionOffset.ShouldBe(new TopicPartitionOffset(TopicPartition, Offset.Unset));
        deliveryReport.Message.ShouldBeSameAs(message);
    }

    [Fact]
    public async Task Produce_ShouldThrowWithoutInvokingHandler_WhenProduceFailsAndDeliveryReportsAreDisabled()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(new KafkaException(ErrorCode.Local_QueueFull));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                EnableDeliveryReports = false
            });
        int handlerInvocations = 0;

        Action act = () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), _ => handlerInvocations++);

        act.ShouldThrow<KafkaException>().Error.Code.ShouldBe(ErrorCode.Local_QueueFull);
        handlerInvocations.ShouldBe(0);
    }

    [Fact]
    public async Task Produce_ShouldNotThrow_WhenHandlerThrowsAndDeliveryReportsAreDisabled()
    {
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync(
            new KafkaProducerConfiguration
            {
                EnableDeliveryReports = false
            });

        Action act = () => producer.Produce(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            _ => throw new InvalidOperationException("test"));

        act.ShouldNotThrow();
        _confluentProducer1.Received(1).Produce(TopicPartition, Arg.Any<Message<byte[]?, byte[]?>>());
    }

    [Fact]
    public async Task ProduceAsync_ShouldBeCanceled_WhenCancellationIsRequested()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        using CancellationTokenSource cancellationTokenSource = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            cancellationTokenSource.Token);

        await cancellationTokenSource.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(produceTask.WaitAsync(Timeout));

        // The delivery report of the canceled produce completes its delivery, which isn't failed on disconnect
        confluentDeliveryHandlers.Single().Invoke(CreateDeliveryReport());
        await producer.DisconnectAsync();

        produceTask.IsCanceled.ShouldBeTrue();
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task ProduceAsync_ShouldBeCanceledAndProduce_WhenAlreadyCanceled()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer1);
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            new CancellationToken(true));

        await Should.ThrowAsync<OperationCanceledException>(produceTask.WaitAsync(Timeout));
        confluentDeliveryHandlers.Count.ShouldBe(1);

        await producer.DisconnectAsync();

        produceTask.IsCanceled.ShouldBeTrue();
    }

    [Fact]
    public async Task ProduceAsync_ShouldFailPendingDeliveries_WhenProducerIsDisposedAfterFatalError()
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = [];
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(call =>
            {
                if (confluentDeliveryHandlers.Count == 2)
                    throw CreateFatalException();

                confluentDeliveryHandlers.Add(call.Arg<Action<DeliveryReport<byte[]?, byte[]?>>>());
            });
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add);
        Task<DeliveryResult<byte[]?, byte[]?>> pendingProduceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);

        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        (await act.ShouldThrowAsync<KafkaException>()).Error.IsFatal.ShouldBeTrue();
        (await deliveryReports.WaitForSingleAsync()).Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            pendingProduceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        confluentDeliveryHandlers.Count.ShouldBe(2);
        _confluentProducer1.Received(1).Dispose();
        _confluentProducer1.DidNotReceive().Flush(Arg.Any<TimeSpan>());
    }

    [Fact]
    public async Task ProduceAsync_ShouldNotAffectRecreatedProducer_WhenConcurrentFatalErrorOccursInDisposedProducer()
    {
        TaskCompletionSource confluentBeginTransactionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConfluentBeginTransaction = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confluentProducer1
            .When(confluentProducer => confluentProducer.BeginTransaction())
            .Do(_ =>
            {
                confluentBeginTransactionStarted.SetResult();
                releaseConfluentBeginTransaction.Task.Wait(Timeout);
                throw CreateFatalException();
            });
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(CreateFatalException());
        List<Action<DeliveryReport<byte[]?, byte[]?>>> confluentDeliveryHandlers = CaptureDeliveryHandlers(_confluentProducer2);
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        // A first call fails after the producer is disposed and recreated by a second call
        Task blockedBeginTransactionTask = Task.Run(producer.BeginTransaction);
        await confluentBeginTransactionStarted.Task.WaitAsync(Timeout);
        await Should.ThrowAsync<KafkaException>(() => producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None));
        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add);
        Task<DeliveryResult<byte[]?, byte[]?>> pendingProduceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);
        releaseConfluentBeginTransaction.SetResult();
        (await Should.ThrowAsync<KafkaException>(blockedBeginTransactionTask.WaitAsync(Timeout))).Error.IsFatal.ShouldBeTrue();

        DeliveryReport<byte[]?, byte[]?> deliveryReport = CreateDeliveryReport();
        confluentDeliveryHandlers[0].Invoke(CreateDeliveryReport());
        confluentDeliveryHandlers[1].Invoke(deliveryReport);

        (await pendingProduceTask.WaitAsync(Timeout)).ShouldBeSameAs(deliveryReport);
        deliveryReports.Reports.ShouldHaveSingleItem().Error.IsError.ShouldBeFalse();
        _confluentProducer1.Received(1).Dispose();
        _confluentProducer2.DidNotReceive().Dispose();
        _producerBuilder.Received(2).Build();
    }

    [Fact]
    public async Task Produce_ShouldNotThrow_WhenDeliveryIsFailedByConcurrentDisposal()
    {
        TaskCompletionSource confluentProduceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConfluentProduce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(_ =>
            {
                confluentProduceStarted.SetResult();
                releaseConfluentProduce.Task.Wait(Timeout);
                throw new ObjectDisposedException("producer");
            });
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        // The producer is disposed while Produce is running, then Produce fails because of the disposal
        Task produceTask = Task.Run(() => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add));
        await confluentProduceStarted.Task.WaitAsync(Timeout);
        await producer.DisconnectAsync();
        releaseConfluentProduce.SetResult();

        await produceTask.WaitAsync(Timeout);
        (await deliveryReports.WaitForSingleAsync()).Error.Code.ShouldBe(ErrorCode.Local_Destroy);
    }

    [Fact]
    public async Task Produce_ShouldThrowWithoutInvokingHandler_WhenProduceFailsBeforeDisposal()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(new KafkaException(ErrorCode.Local_QueueFull));
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Action act = () => producer.Produce(TopicPartition, new Message<byte[]?, byte[]?>(), deliveryReports.Add);

        act.ShouldThrow<KafkaException>().Error.Code.ShouldBe(ErrorCode.Local_QueueFull);
        await producer.DisconnectAsync();
        deliveryReports.Reports.ShouldBeEmpty();
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_ShouldFail_WhenDeliveryIsFailedByConcurrentDisposal(bool throwAfterDisposal)
    {
        TaskCompletionSource confluentProduceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseConfluentProduce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(_ =>
            {
                confluentProduceStarted.SetResult();
                releaseConfluentProduce.Task.Wait(Timeout);
                ObjectDisposedException.ThrowIf(throwAfterDisposal, "producer");
            });
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        // The producer is disposed while Produce is running, then Produce returns or fails because of the disposal
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = Task.Run(() => producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None));
        await confluentProduceStarted.Task.WaitAsync(Timeout);
        await producer.DisconnectAsync();
        releaseConfluentProduce.SetResult();

        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            produceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
    }

    [Fact]
    public async Task ProduceAsync_ShouldThrowWithoutFailingDelivery_WhenProduceFailsBeforeDisposal()
    {
        _confluentProducer1
            .When(confluentProducer => confluentProducer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Throw(new KafkaException(ErrorCode.Local_QueueFull));
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();

        Func<Task> act = () => producer.ProduceAsync(TopicPartition, new Message<byte[]?, byte[]?>(), CancellationToken.None);

        (await act.ShouldThrowAsync<KafkaException>()).Error.Code.ShouldBe(ErrorCode.Local_QueueFull);
        await producer.DisconnectAsync();
        _logger.DidNotReceive(LogLevel.Warning, null, eventId: 2023);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFailPendingDeliveriesWithinFlushTimeout_WhenMessagesCannotBeDelivered()
    {
        await using DisconnectingLoopbackServer server = new();
        ConfluentProducerWrapper producer = new(
            "test",
            new ConfluentProducerBuilder(),
            new KafkaProducerConfiguration
            {
                BootstrapServers = server.BootstrapServers,
                FlushTimeout = TimeSpan.FromMilliseconds(200)
            },
            _callbacksInvoker,
            TimeProvider.System,
            _logger);
        _ = CreateKafkaProducer(producer);
        await producer.ConnectAsync();
        DeliveryReportsCollector deliveryReports = new();

        producer.Produce(TopicPartition, new Message<byte[]?, byte[]?> { Value = [1, 2, 3] }, deliveryReports.Add);
        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = producer.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?> { Value = [1, 2, 3] },
            CancellationToken.None);

        // Without the flush timeout, the disconnection would wait for the message timeout (5 minutes by default)
        await producer.DisconnectAsync().AsTask().WaitAsync(Timeout);

        (await deliveryReports.WaitForSingleAsync()).Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            produceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        _logger.Received(
            LogLevel.Warning,
            null,
            "2 pending messages weren't acknowledged within 00:00:00.2000000 | ProducerName: test",
            2023);
    }

    [Fact]
    public void Producer_ShouldThrow_WhenNotInitialized()
    {
        ConfluentProducerWrapper producer = new("test", _producerBuilder, new KafkaProducerConfiguration(), _callbacksInvoker, TimeProvider.System, _logger);

        Action act = () => _ = producer.Producer;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The producer is not initialized yet.");
    }

    [Fact]
    public void Producer_ShouldReturnKafkaProducerUsingWrapper()
    {
        ConfluentProducerWrapper producer = new("test", _producerBuilder, new KafkaProducerConfiguration(), _callbacksInvoker, TimeProvider.System, _logger);

        KafkaProducer kafkaProducer = new(
            "test",
            producer,
            new KafkaProducerConfiguration
            {
                Endpoints = new ValueReadOnlyCollection<KafkaProducerEndpointConfiguration>(
                [
                    new KafkaProducerEndpointConfiguration
                    {
                        EndpointResolver = new KafkaStaticProducerEndpointResolver("topic")
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IProducerBehavior>>(),
            Substitute.For<IServiceProvider>(),
            Substitute.For<ISilverbackLogger<KafkaProducer>>());

        producer.Producer.ShouldBeSameAs(kafkaProducer);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldIgnoreException_WhenDeliveryHandlerThrowsOnFailedDelivery()
    {
        CaptureDeliveryHandlers(_confluentProducer1);
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper producer = await CreateConnectedProducerAsync();
        producer.Produce(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            deliveryReport =>
            {
                deliveryReports.Add(deliveryReport);
                throw new InvalidOperationException("Handler failed.");
            });

        await producer.DisconnectAsync();

        (await deliveryReports.WaitForSingleAsync()).Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        producer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // The instance is disposed after the producing thread got it from the wrapper and before it registered the delivery
    [Fact]
    public async Task ConfluentProducerInstanceProduce_ShouldProduceAndFailDelivery_WhenDisposedBeforeProducing()
    {
        ConfluentProducerWrapper.ConfluentProducerInstance confluentProducerInstance = new(_confluentProducer1, true);
        DeliveryReportsCollector deliveryReports = new();
        byte[] key = [1, 2, 3];
        confluentProducerInstance.DisposeAndFailPendingDeliveries().ShouldBe(0);

        confluentProducerInstance.Produce(TopicPartition, new Message<byte[]?, byte[]?> { Key = key }, deliveryReports.Add);

        DeliveryReport<byte[]?, byte[]?> deliveryReport = await deliveryReports.WaitForSingleAsync();
        deliveryReport.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        deliveryReport.Status.ShouldBe(PersistenceStatus.PossiblyPersisted);
        deliveryReport.Message.Key.ShouldBe(key);
        _confluentProducer1.Received(1).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    // The instance is disposed after the producing thread got it from the wrapper and before it registered the delivery
    [Fact]
    public async Task ConfluentProducerInstanceProduceAsync_ShouldProduceAndFail_WhenDisposedBeforeProducing()
    {
        ConfluentProducerWrapper.ConfluentProducerInstance confluentProducerInstance = new(_confluentProducer1, true);
        confluentProducerInstance.DisposeAndFailPendingDeliveries().ShouldBe(0);

        Task<DeliveryResult<byte[]?, byte[]?>> produceTask = confluentProducerInstance.ProduceAsync(
            TopicPartition,
            new Message<byte[]?, byte[]?>(),
            CancellationToken.None);

        ProduceException<byte[]?, byte[]?> exception = await Should.ThrowAsync<ProduceException<byte[]?, byte[]?>>(
            produceTask.WaitAsync(Timeout));
        exception.Error.Code.ShouldBe(ErrorCode.Local_Destroy);
        _confluentProducer1.Received(1).Produce(
            TopicPartition,
            Arg.Any<Message<byte[]?, byte[]?>>(),
            Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>());
    }

    // The delivery is reported between the snapshot of the pending deliveries taken by the disposal and their failure
    [Fact]
    public void PendingProduceFail_ShouldReturnFalseWithoutFailingDelivery_WhenAlreadyReported()
    {
        ConfluentProducerWrapper.ConfluentProducerInstance confluentProducerInstance = new(_confluentProducer1, true);
        DeliveryReportsCollector deliveryReports = new();
        ConfluentProducerWrapper.PendingProduce pendingDelivery = new(confluentProducerInstance, TopicPartition, null, deliveryReports.Add);
        DeliveryReport<byte[]?, byte[]?> deliveryReport = CreateDeliveryReport();
        pendingDelivery.OnDeliveryReport(deliveryReport);

        bool isFailed = pendingDelivery.Fail();

        isFailed.ShouldBeFalse();
        deliveryReports.Reports.ShouldHaveSingleItem().ShouldBeSameAs(deliveryReport);
    }

    // The delivery is reported between the snapshot of the pending deliveries taken by the disposal and their failure
    [Fact]
    public async Task PendingProduceAsyncFail_ShouldReturnFalseWithoutFailingTask_WhenAlreadyReported()
    {
        ConfluentProducerWrapper.ConfluentProducerInstance confluentProducerInstance = new(_confluentProducer1, true);
        ConfluentProducerWrapper.PendingProduceAsync pendingDelivery = new(
            confluentProducerInstance,
            TopicPartition,
            null,
            CancellationToken.None);
        DeliveryReport<byte[]?, byte[]?> deliveryReport = CreateDeliveryReport();
        pendingDelivery.OnDeliveryReport(deliveryReport);

        bool isFailed = pendingDelivery.Fail();

        isFailed.ShouldBeFalse();
        (await pendingDelivery.Task.WaitAsync(Timeout)).ShouldBeSameAs(deliveryReport);
    }

    private static Error CreateFatalError() => new(ErrorCode.Local_Fatal, "Fatal error", true);

    private static KafkaException CreateFatalException() => new(CreateFatalError());

    private static DeliveryReport<byte[]?, byte[]?> CreateDeliveryReport(Error? error = null) =>
        new()
        {
            Error = error ?? new Error(ErrorCode.NoError),
            Status = error == null ? PersistenceStatus.Persisted : PersistenceStatus.NotPersisted,
            TopicPartitionOffset = new TopicPartitionOffset("topic", 0, 42)
        };

    // Each produced message is reported with the next error, then successfully
    private static void ReportDeliveriesSynchronously(IProducer<byte[]?, byte[]?> confluentProducer, params Error[] errors)
    {
        int producedMessagesCount = 0;
        confluentProducer
            .When(producer => producer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(call =>
            {
                int index = Interlocked.Increment(ref producedMessagesCount) - 1;
                Error? error = index < errors.Length ? errors[index] : null;
                call.Arg<Action<DeliveryReport<byte[]?, byte[]?>>>().Invoke(CreateDeliveryReport(error));
            });
    }

    private static List<Action<DeliveryReport<byte[]?, byte[]?>>> CaptureDeliveryHandlers(IProducer<byte[]?, byte[]?> confluentProducer)
    {
        List<Action<DeliveryReport<byte[]?, byte[]?>>> deliveryHandlers = [];
        confluentProducer
            .When(producer => producer.Produce(
                Arg.Any<TopicPartition>(),
                Arg.Any<Message<byte[]?, byte[]?>>(),
                Arg.Any<Action<DeliveryReport<byte[]?, byte[]?>>>()))
            .Do(call => deliveryHandlers.Add(call.Arg<Action<DeliveryReport<byte[]?, byte[]?>>>()));

        return deliveryHandlers;
    }

    private static KafkaProducer CreateKafkaProducer(ConfluentProducerWrapper producerWrapper) =>
        new(
            "test",
            producerWrapper,
            new KafkaProducerConfiguration
            {
                Endpoints = new ValueReadOnlyCollection<KafkaProducerEndpointConfiguration>(
                [
                    new KafkaProducerEndpointConfiguration
                    {
                        EndpointResolver = new KafkaStaticProducerEndpointResolver("topic")
                    }
                ])
            },
            Substitute.For<IBrokerBehaviorsProvider<IProducerBehavior>>(),
            Substitute.For<IServiceProvider>(),
            Substitute.For<ISilverbackLogger<KafkaProducer>>());

    private async Task<ConfluentProducerWrapper> CreateConnectedProducerAsync(KafkaProducerConfiguration? configuration = null)
    {
        ConfluentProducerWrapper producer = new("test", _producerBuilder, configuration ?? new KafkaProducerConfiguration(), _callbacksInvoker, TimeProvider.System, _logger);
        await producer.ConnectAsync();

        return producer;
    }

    private sealed class DeliveryReportsCollector
    {
        private readonly ConcurrentQueue<DeliveryReport<byte[]?, byte[]?>> _reports = new();

        private readonly TaskCompletionSource _reportReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<DeliveryReport<byte[]?, byte[]?>> Reports => _reports;

        public void Add(DeliveryReport<byte[]?, byte[]?> deliveryReport)
        {
            _reports.Enqueue(deliveryReport);
            _reportReceived.TrySetResult();
        }

        public async Task<DeliveryReport<byte[]?, byte[]?>> WaitForSingleAsync()
        {
            await _reportReceived.Task.WaitAsync(Timeout);
            return _reports.ShouldHaveSingleItem();
        }
    }
}
