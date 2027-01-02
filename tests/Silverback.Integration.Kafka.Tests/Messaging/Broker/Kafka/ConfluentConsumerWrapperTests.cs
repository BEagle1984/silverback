// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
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
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ConfluentConsumerWrapperTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly IConfluentConsumerBuilder _consumerBuilder = Substitute.For<IConfluentConsumerBuilder>();

    private readonly IConsumer<byte[]?, byte[]?> _confluentConsumer = Substitute.For<IConsumer<byte[]?, byte[]?>>();

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    private readonly IConfluentAdminClientFactory _adminClientFactory = Substitute.For<IConfluentAdminClientFactory>();

    private readonly IBrokerClientCallbacksInvoker _consumerCallbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    private readonly IKafkaOffsetStoreFactory _offsetStoreFactory = Substitute.For<IKafkaOffsetStoreFactory>();

    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    private readonly ISilverbackLogger _logger = Substitute.For<ISilverbackLogger>();

    private readonly LoggerSubstitute<ConfluentConsumerWrapperTests> _loggerSubstitute = new(LogLevel.Trace);

    public ConfluentConsumerWrapperTests()
    {
        _logger.InnerLogger.Returns(_loggerSubstitute);
        _logger.IsEnabled(Arg.Any<LogEvent>()).Returns(true);

        _consumerBuilder.SetConfig(Arg.Any<ConsumerConfig>()).Returns(_consumerBuilder);
        _consumerBuilder.SetErrorHandler(Arg.Any<Action<IConsumer<byte[]?, byte[]?>, Error>>()).Returns(_consumerBuilder);
        _consumerBuilder.Build().Returns(_confluentConsumer);
        _confluentConsumer.Assignment.Returns(_ => []);
        _confluentConsumer.MemberId.Returns("member-1");
    }

    [Fact]
    public async Task ConnectAsync_ShouldSubscribeTopics()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Beginning),
                        new TopicPartitionOffset("topic2", Partition.Any, Offset.Beginning)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };

        ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);

        await consumer.ConnectAsync();

        _confluentConsumer.Received(1).Subscribe(
            Arg.Is<IEnumerable<string>>(enumerable =>
                enumerable.SequenceEqual(new[] { "topic1", "topic2" })));
    }

    [Fact]
    public async Task ConnectAsync_ShouldSubscribeWithRegex()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("^test_[0-9]*", Partition.Any, Offset.Beginning)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };

        ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);

        await consumer.ConnectAsync();

        _confluentConsumer.Received(1).Subscribe(
            Arg.Is<IEnumerable<string>>(enumerable =>
                enumerable.SequenceEqual(new[] { "^test_[0-9]*" })));
    }

    [Fact]
    public async Task ConnectAsync_ShouldAssignSpecificPartitions()
    {
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("topic1", 1, Offset.Beginning),
                        new TopicPartitionOffset("topic1", 2, 42),
                        new TopicPartitionOffset("topic2", 3, Offset.Beginning)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };

        await using ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);

        consumer.Consumer = GetKafkaConsumer(consumer);

        await consumer.ConnectAsync();

        _confluentConsumer.Received(1).Assign(
            Arg.Is<IEnumerable<TopicPartitionOffset>>(enumerable =>
                enumerable.SequenceEqual(
                    new[]
                    {
                        new TopicPartitionOffset("topic1", 1, Offset.Beginning),
                        new TopicPartitionOffset("topic1", 2, 42),
                        new TopicPartitionOffset("topic2", 3, Offset.Beginning)
                    })));
    }

    [Fact]
    public async Task StoreOffset_ShouldStoreLocallyWithoutCommitting_WhenOffsetsCommitIsDisabled()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(commitOffsets: false);
        TopicPartitionOffset offset = new("topic", 0, 2);

        consumer.StoreOffset(offset);
        consumer.Commit().Offsets.ShouldBeEmpty();
        consumer.Commit([offset]).Offsets.ShouldBeEmpty();
        await consumer.DisconnectAsync();

        _confluentConsumer.Received(1).StoreOffset(offset);
        _confluentConsumer.DidNotReceive().Commit();
        _confluentConsumer.DidNotReceive().Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldReturnCommittedOffsets(bool isExplicit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset[] offsets = [new("topic", 0, 2), new("topic", 1, 5)];
        _confluentConsumer.Commit().Returns([.. offsets]);

        CommittedOffsets committedOffsets = isExplicit ? consumer.Commit(offsets) : consumer.Commit();

        committedOffsets.Error.Code.ShouldBe(ErrorCode.NoError);
        committedOffsets.Offsets.Select(offset => offset.TopicPartitionOffset).ShouldBe(offsets);
        committedOffsets.Offsets.ShouldAllBe(offset => !offset.Error.IsError);
        _confluentConsumer.Received(isExplicit ? 1 : 0).Commit(ArgIsSequence(offsets));
        _confluentConsumer.Received(isExplicit ? 0 : 1).Commit();
    }

    [Theory]
    [InlineData(ErrorCode.UnknownMemberId, false)]
    [InlineData(ErrorCode.UnknownMemberId, true)]
    [InlineData(ErrorCode.Local_TimedOut, false)]
    [InlineData(ErrorCode.Local_TimedOut, true)]
    [InlineData(ErrorCode.Local_NoOffset, false)]
    public async Task Commit_ShouldReturnError_WhenKafkaExceptionIsThrown(ErrorCode errorCode, bool isExplicit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset[] offsets = [new("topic", 0, 2)];
        KafkaException exception = new(new Error(errorCode));
        _confluentConsumer.Commit().Returns(_ => throw exception);
        _confluentConsumer.When(native => native.Commit(ArgIsSequence(offsets))).Do(_ => throw exception);

        CommittedOffsets committedOffsets = isExplicit ? consumer.Commit(offsets) : consumer.Commit();

        committedOffsets.Error.Code.ShouldBe(errorCode);
        committedOffsets.Offsets.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldReturnErrorOfEachPartition_WhenPartitionCommitFails(bool isExplicit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset[] offsets = [new("topic", 0, 1)];
        List<TopicPartitionOffsetError> results = [new(offsets[0], new Error(ErrorCode.UnknownMemberId))];
        TopicPartitionOffsetException exception = new(results);
        _confluentConsumer.Commit().Returns(_ => throw exception);
        _confluentConsumer.When(native => native.Commit(ArgIsSequence(offsets))).Do(_ => throw exception);

        CommittedOffsets committedOffsets = isExplicit ? consumer.Commit(offsets) : consumer.Commit();

        committedOffsets.Error.ShouldBe(exception.Error);
        committedOffsets.Offsets.ShouldBe(results);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldNotSendOffsets_WhenAssignmentIsLost(bool isStaticAssignment)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(false, staticAssignment: isStaticAssignment);
        TopicPartitionOffset[] offsets = [new("topic", 0, 2)];
        _confluentConsumer.MemberId.Returns("");

        CommittedOffsets committedOffsets = consumer.Commit(offsets);

        // A static assignment never has a member id
        committedOffsets.Error.Code.ShouldBe(isStaticAssignment ? ErrorCode.NoError : ErrorCode.Local_AssignmentLost);
        _confluentConsumer.Received(isStaticAssignment ? 1 : 0).Commit(ArgIsSequence(offsets));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_ShouldThrow_WhenNotConnected(bool isExplicit)
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => _ = isExplicit ? consumer.Commit([new TopicPartitionOffset("topic", 0, 2)]) : consumer.Commit();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The tasks are awaited before the consumer is disposed")]
    public async Task CommitAndOffsetsForTimes_ShouldNotBlockOtherCallsButDelayRelease(bool commit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset offset = new("topic", 0, 2);
        ConcurrentQueue<string> nativeCalls = [];
        TaskCompletionSource blockingCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseBlockingCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        List<TopicPartitionOffset> WaitForBroker()
        {
            blockingCallStarted.TrySetResult();
            releaseBlockingCall.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            nativeCalls.Enqueue("BlockingCall");
            return [];
        }

        _confluentConsumer.Commit().Returns(_ => WaitForBroker());
        _confluentConsumer.OffsetsForTimes(Arg.Any<IEnumerable<TopicPartitionTimestamp>>(), Arg.Any<TimeSpan>())
            .Returns(_ => WaitForBroker());
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));

        Task blockingCall = Task.Run(() =>
        {
            if (commit)
                consumer.Commit();
            else
                consumer.OffsetsForTimes([], TimeSpan.FromSeconds(1));
        });
        await blockingCallStarted.Task.WaitAsync(Timeout);

        await Task.Run(() => consumer.StoreOffset(offset)).WaitAsync(Timeout);

        Task disconnectTask = Task.Run(() => consumer.DisconnectAsync().AsTask());
        await AsyncTestingUtil.WaitAsync(() => IsRefusingCalls(consumer), Timeout);

        nativeCalls.ShouldBeEmpty();
        disconnectTask.IsCompleted.ShouldBeFalse();

        releaseBlockingCall.SetResult();
        await Task.WhenAll(blockingCall, disconnectTask).WaitAsync(Timeout);

        nativeCalls.ShouldBe(["BlockingCall", "Unsubscribe", "Close"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The tasks are awaited before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldWaitForAllBlockingCalls()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        ConcurrentQueue<string> nativeCalls = [];
        using SemaphoreSlim blockingCallsStarted = new(0);
        TaskCompletionSource releaseCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseLookup = new(TaskCreationOptions.RunContinuationsAsynchronously);

        List<TopicPartitionOffset> WaitForBroker(string name, TaskCompletionSource release)
        {
            blockingCallsStarted.Release();
            release.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            nativeCalls.Enqueue(name);
            return [];
        }

        _confluentConsumer.Commit().Returns(_ => WaitForBroker("Commit", releaseCommit));
        _confluentConsumer.OffsetsForTimes(Arg.Any<IEnumerable<TopicPartitionTimestamp>>(), Arg.Any<TimeSpan>())
            .Returns(_ => WaitForBroker("Lookup", releaseLookup));
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));

        Task commit = Task.Run(() => consumer.Commit());
        Task lookup = Task.Run(() => consumer.OffsetsForTimes([], TimeSpan.FromSeconds(1)));
        (await blockingCallsStarted.WaitAsync(Timeout)).ShouldBeTrue();
        (await blockingCallsStarted.WaitAsync(Timeout)).ShouldBeTrue();
        Task disconnectTask = Task.Run(() => consumer.DisconnectAsync().AsTask());
        await AsyncTestingUtil.WaitAsync(() => IsRefusingCalls(consumer), Timeout);

        releaseCommit.SetResult();
        await commit.WaitAsync(Timeout);
        await Task.Delay(100);
        nativeCalls.ShouldBe(["Commit"]);

        releaseLookup.SetResult();
        await Task.WhenAll(lookup, disconnectTask).WaitAsync(Timeout);
        nativeCalls.ShouldBe(["Commit", "Lookup", "Unsubscribe", "Close"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The disconnection is awaited before the disposal")]
    public async Task DisconnectAsync_ShouldWaitForCommittedCallbacks_WhenCloseFails()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource callbackReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumerCallbacksInvoker.When(async invoker => await invoker.InvokeAsync(Arg.Any<Func<IKafkaOffsetCommittedCallback, Task>>())).Do(_ =>
        {
            callbackStarted.TrySetResult();
            callbackReleased.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        });
        KafkaConsumer kafkaConsumer = consumer.Consumer;
        _confluentConsumer.When(native => native.Close()).Do(_ =>
        {
            kafkaConsumer.OnAutoCommitted(
                new CommittedOffsets(
                    [new TopicPartitionOffsetError("topic", 0, 1, new Error(ErrorCode.NoError))],
                    new Error(ErrorCode.NoError)));
            throw new KafkaException(ErrorCode.Local_State);
        });

        Task disconnectTask = Task.Run(() => consumer.DisconnectAsync().AsTask());
        await callbackStarted.Task.WaitAsync(Timeout);

        await Should.ThrowAsync<TimeoutException>(() => disconnectTask.WaitAsync(TimeSpan.FromMilliseconds(100)));

        callbackReleased.SetResult();
        await Should.ThrowAsync<KafkaException>(() => disconnectTask.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The disconnection is awaited before the disposal")]
    public async Task DisconnectAsync_ShouldWaitForCommittedCallbacks(bool enableAutoCommit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(enableAutoCommit);
        TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumerCallbacksInvoker.When(async invoker => await invoker.InvokeAsync(Arg.Any<Func<IKafkaOffsetCommittedCallback, Task>>())).Do(_ =>
        {
            callbackStarted.TrySetResult();
            releaseCallback.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        });
        KafkaConsumer kafkaConsumer = consumer.Consumer;

        static CommittedOffsets CreateAutoCommitResult() =>
            new([new TopicPartitionOffsetError("topic", 0, 1, new Error(ErrorCode.NoError))], new Error(ErrorCode.NoError));

        _confluentConsumer.When(native => native.Close())
            .Do(_ => kafkaConsumer.OnAutoCommitted(CreateAutoCommitResult()));

        Task disconnectTask = Task.Run(() => consumer.DisconnectAsync().AsTask());
        await callbackStarted.Task.WaitAsync(Timeout);

        await Should.ThrowAsync<TimeoutException>(() => disconnectTask.WaitAsync(TimeSpan.FromMilliseconds(100)));

        releaseCallback.SetResult();
        await disconnectTask.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The late call completes before the consumer is disposed")]
    public async Task StoreOffsetAndCommit_ShouldThrowWithoutCallingClient_WhenClientIsReleased(bool commit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset offset = new("topic", 0, 2);
        Action act = commit ? () => consumer.Commit() : () => consumer.StoreOffset(offset);
        Task lateCall = Task.CompletedTask;
        bool lateCallCompleted = false;

        // A late call from a processing thread racing the release of the native consumer
        _confluentConsumer.When(native => native.Dispose()).Do(_ =>
        {
            lateCall = Task.Run(act);
            lateCallCompleted = SpinWait.SpinUntil(() => lateCall.IsCompleted, Timeout);
        });

        await consumer.DisconnectAsync().AsTask().WaitAsync(Timeout);

        lateCallCompleted.ShouldBeTrue();
        await Should.ThrowAsync<InvalidOperationException>(lateCall);
        act.ShouldThrow<InvalidOperationException>();
        _confluentConsumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        _confluentConsumer.DidNotReceive().Commit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldCloseAndDisposeClient_WhenFinalCommitFails(bool partitionError)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(false, staticAssignment: true, commitOffsetEach: 100);
        KafkaException exception = partitionError
            ? new TopicPartitionOffsetException(
                [
                    new TopicPartitionOffsetError(new TopicPartitionOffset("topic", 0, 1), new Error(ErrorCode.UnknownMemberId))
                ])
            : new KafkaException(new Error(ErrorCode.UnknownMemberId));
        ConcurrentQueue<string> nativeCalls = [];
        _confluentConsumer.When(native => native.Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>())).Do(call =>
        {
            nativeCalls.Enqueue($"Commit {string.Join(',', call.Arg<IEnumerable<TopicPartitionOffset>>())}");
            throw exception;
        });
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));
        await ConsumeAndStoreOffsetAsync(consumer);

        await consumer.DisconnectAsync();

        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        _confluentConsumer.Received(1).Close();
        _confluentConsumer.Received(1).Dispose();

        // Repeated cleanup must not commit or dispose the released native client again
        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Commit topic [[0]] @1", "Close"]);
        _confluentConsumer.Received(1).Dispose();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The assertion delegate is awaited before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldDisposeClient_WhenCloseFails()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        KafkaException exception = new(new Error(ErrorCode.Local_Fail));
        _confluentConsumer.When(native => native.Close()).Do(_ => throw exception);

        Func<Task> act = () => consumer.DisconnectAsync().AsTask();

        (await act.ShouldThrowAsync<KafkaException>()).ShouldBeSameAs(exception);
        _confluentConsumer.Received(1).Dispose();

        consumer.Status.ShouldBe(ClientStatus.Disconnected);

        await consumer.DisconnectAsync();

        _confluentConsumer.Received(1).Close();
        _confluentConsumer.Received(1).Dispose();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotCommit_WhenNoOffsetIsStored()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(false);

        await consumer.DisconnectAsync();

        _confluentConsumer.DidNotReceive().Commit();
        _confluentConsumer.DidNotReceive().Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>());

        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        _confluentConsumer.Received(1).Close();
        _confluentConsumer.Received(1).Dispose();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The tasks are awaited before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldWaitForPendingStoreOffset_BeforeClosingClient()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset offset = new("topic", 0, 2);
        ConcurrentQueue<string> nativeCalls = [];
        TaskCompletionSource storeOffsetStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseStoreOffset = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _confluentConsumer.When(native => native.StoreOffset(offset)).Do(_ =>
        {
            storeOffsetStarted.TrySetResult();
            releaseStoreOffset.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            nativeCalls.Enqueue("StoreOffset");
        });

        _confluentConsumer.When(native => native.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(_ => nativeCalls.Enqueue("Pause"));
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));
        _confluentConsumer.When(native => native.Dispose()).Do(_ => nativeCalls.Enqueue("Dispose"));

        consumer.Disconnecting.AddHandler(_ =>
        {
            disconnecting.TrySetResult();
            return ValueTask.CompletedTask;
        });

        Task storeOffsetTask = Task.Run(() => consumer.StoreOffset(offset));
        await storeOffsetStarted.Task.WaitAsync(Timeout);

        Task disconnectTask = Task.Run(() => consumer.DisconnectAsync().AsTask());
        await disconnecting.Task.WaitAsync(Timeout);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        nativeCalls.ShouldBeEmpty();
        disconnectTask.IsCompleted.ShouldBeFalse();

        releaseStoreOffset.SetResult();
        await Task.WhenAll(storeOffsetTask, disconnectTask).WaitAsync(Timeout);

        nativeCalls.ShouldBe(["StoreOffset", "Pause", "Unsubscribe", "Close", "Dispose"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The late call completes before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldNotDeadlock_WhenCallbacksWaitForStoreOffsetOrCommitFromAnotherThread(bool commit, bool leavingGroup)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset offset = new("topic", 0, 2);
        Action act = commit ? () => consumer.Commit() : () => consumer.StoreOffset(offset);
        ConcurrentQueue<string> nativeCalls = [];
        Task lateCall = Task.CompletedTask;
        bool lateCallCompleted = false;

        // Like the revocation callbacks waiting for the processing, which stores and commits the offsets. They run in the polls while
        // leaving the group, or in Close.
        void RunLateCall()
        {
            lateCall = Task.Run(act);
            lateCallCompleted = SpinWait.SpinUntil(() => lateCall.IsCompleted, Timeout);
        }

        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));

        if (leavingGroup)
        {
            _confluentConsumer.When(native => native.Consume(Arg.Any<TimeSpan>())).Do(_ =>
            {
                // The consume loop polls until the disconnect stops it
                if (!nativeCalls.Contains("Unsubscribe") || nativeCalls.Contains("LateCall"))
                    return;

                nativeCalls.Enqueue("LateCall");
                RunLateCall();
            });
        }
        else
        {
            _confluentConsumer.When(native => native.Close()).Do(_ => RunLateCall());
        }

        await consumer.DisconnectAsync().AsTask().WaitAsync(Timeout);

        lateCallCompleted.ShouldBeTrue();
        await Should.ThrowAsync<InvalidOperationException>(lateCall);
        _confluentConsumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        _confluentConsumer.DidNotReceive().Commit();
        _confluentConsumer.Received(1).Close();
        _confluentConsumer.Received(1).Dispose();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callbacks run before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldLeaveGroupAndRunPendingCallbacks_BeforeClosing()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        ConcurrentQueue<string> nativeCalls = [];
        List<TopicPartition> assignment = [new("topic", 0)];

        _confluentConsumer.Assignment.Returns(_ => assignment);
        _confluentConsumer.Commit().Returns(_ => []);

        _confluentConsumer.When(native => native.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
        {
            IEnumerable<int> partitions = call.Arg<IEnumerable<TopicPartition>>().Select(partition => partition.Partition.Value);
            nativeCalls.Enqueue($"Pause {string.Join(',', partitions)}");
        });

        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));

        // A pending assignment, a prefetched record and then the revocation following the unsubscribe
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.Contains("Unsubscribe"))
                return null;

            nativeCalls.Enqueue("Consume");

            switch (nativeCalls.Count(call => call == "Consume"))
            {
                case 1:
                    assignment.Add(new TopicPartition("topic", 1));
                    return null;
                case 2:
                    return new ConsumeResult<byte[]?, byte[]?>();
                default:
                    // The revocation commits from the disconnecting thread
                    consumer.Commit();
                    assignment.Clear();
                    return null;
            }
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Pause 0", "Unsubscribe", "Consume", "Consume", "Consume", "Close"]);
        _confluentConsumer.Received(1).Consume(TimeSpan.Zero);
        _confluentConsumer.Received(1).Commit();
        _confluentConsumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        _confluentConsumer.DidNotReceive().StoreOffset(Arg.Any<ConsumeResult<byte[]?, byte[]?>>());
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(GroupProtocol.Classic, null)]
    [InlineData(null, "")]
    public async Task DisconnectAsync_ShouldWaitUntilGroupIsLeft_WhenUsingCooperativeAssignmentStrategy(
        GroupProtocol? groupProtocol,
        string? groupInstanceId)
    {
        await using ConfluentConsumerWrapper consumer =
            await GetConnectedConsumerAsync(
                groupProtocol: groupProtocol,
                partitionAssignmentStrategy: PartitionAssignmentStrategy.CooperativeSticky,
                groupInstanceId: groupInstanceId);
        ConcurrentQueue<string> nativeCalls = [];
        List<TopicPartition> assignment = [new("topic", 0)];
        string memberId = "member-1";

        _confluentConsumer.Assignment.Returns(_ => assignment);
        _confluentConsumer.MemberId.Returns(_ => memberId);
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));

        // The revocation releases the assignment, then the LeaveGroup is sent after its offsets are committed
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns<ConsumeResult<byte[]?, byte[]?>?>(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.Contains("Unsubscribe"))
                return null;

            nativeCalls.Enqueue("Consume");

            switch (nativeCalls.Count(call => call == "Consume"))
            {
                case 1:
                    assignment.Clear();
                    return null;
                case 2:
                    return null;
                default:
                    memberId = "";
                    return null;
            }
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Unsubscribe", "Consume", "Consume", "Consume", "Close"]);
        _loggerSubstitute.DidNotReceive(LogLevel.Warning, null, eventId: 2045);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, PartitionAssignmentStrategy.Range, null)]
    [InlineData(GroupProtocol.Classic, PartitionAssignmentStrategy.RoundRobin, null)]
    [InlineData(GroupProtocol.Consumer, PartitionAssignmentStrategy.CooperativeSticky, null)]
    [InlineData(GroupProtocol.Consumer, null, "instance-1")]
    public async Task DisconnectAsync_ShouldCloseOnceAssignmentIsReleased_WhenNotUsingCooperativeAssignmentStrategyWithDynamicMembership(
        GroupProtocol? groupProtocol,
        PartitionAssignmentStrategy? partitionAssignmentStrategy,
        string? groupInstanceId)
    {
        await using ConfluentConsumerWrapper consumer =
            await GetConnectedConsumerAsync(
                groupProtocol: groupProtocol,
                partitionAssignmentStrategy: partitionAssignmentStrategy,
                groupInstanceId: groupInstanceId);
        ConcurrentQueue<string> nativeCalls = [];
        List<TopicPartition> assignment = [new("topic", 0)];

        _confluentConsumer.Assignment.Returns(_ => assignment);
        _confluentConsumer.MemberId.Returns("member-1");
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns<ConsumeResult<byte[]?, byte[]?>?>(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.Contains("Unsubscribe"))
                return null;

            nativeCalls.Enqueue("Consume");

            if (nativeCalls.Count(call => call == "Consume") == 2)
                assignment.Clear();

            return null;
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Unsubscribe", "Consume", "Consume", "Close"]);
        _loggerSubstitute.DidNotReceive(LogLevel.Warning, null, eventId: 2045);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(GroupProtocol.Classic, PartitionAssignmentStrategy.Range)]
    [InlineData(null, PartitionAssignmentStrategy.CooperativeSticky)]
    public async Task DisconnectAsync_ShouldCloseWithoutUnsubscribing_WhenStaticMemberOfClassicGroup(
        GroupProtocol? groupProtocol,
        PartitionAssignmentStrategy? partitionAssignmentStrategy)
    {
        await using ConfluentConsumerWrapper consumer =
            await GetConnectedConsumerAsync(
                groupProtocol: groupProtocol,
                partitionAssignmentStrategy: partitionAssignmentStrategy,
                groupInstanceId: "instance-1");
        ConcurrentQueue<string> nativeCalls = [];

        // The assignment isn't released before Close
        _confluentConsumer.Assignment.Returns(_ => [new TopicPartition("topic", 0)]);
        _confluentConsumer.MemberId.Returns("member-1");
        RecordPauseAndClose(nativeCalls);
        _confluentConsumer.When(native => native.Consume(Arg.Any<TimeSpan>())).Do(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.IsEmpty)
                nativeCalls.Enqueue("Consume");
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Pause 0", "Consume", "Close"]);
        _confluentConsumer.DidNotReceive().Unsubscribe();
        _loggerSubstitute.DidNotReceive(LogLevel.Warning, null, eventId: 2045);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldPauseNewAssignment_WhenStaticMemberOfClassicGroupPollsRecord()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(groupInstanceId: "instance-1");
        ConcurrentQueue<string> nativeCalls = [];
        List<TopicPartition> assignment = [new("topic", 0)];

        _confluentConsumer.Assignment.Returns(_ => assignment);
        RecordPauseAndClose(nativeCalls);

        // A callback run by the first poll assigns a partition, whose prefetched record the poll returns
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns<ConsumeResult<byte[]?, byte[]?>?>(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (nativeCalls.IsEmpty)
                return null;

            nativeCalls.Enqueue("Consume");

            if (nativeCalls.Count(call => call == "Consume") > 1)
                return null;

            assignment.Add(new TopicPartition("topic", 1));
            return new ConsumeResult<byte[]?, byte[]?>();
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Pause 0", "Consume", "Pause 0,1", "Consume", "Close"]);
        _confluentConsumer.DidNotReceive().Unsubscribe();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldCloseWithoutLeavingGroup_WhenPartitionsAreStaticallyAssigned()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(staticAssignment: true);

        await consumer.DisconnectAsync();

        _confluentConsumer.DidNotReceive().Pause(Arg.Any<IEnumerable<TopicPartition>>());
        _confluentConsumer.DidNotReceive().Unsubscribe();
        _confluentConsumer.Received(1).Close();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndClose_WhenAssignmentIsNotReleasedWithinTimeout()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        consumer.LeaveGroupTimeout = TimeSpan.FromMilliseconds(100);
        _confluentConsumer.Assignment.Returns(_ => [new TopicPartition("topic", 0)]);

        await consumer.DisconnectAsync();

        _loggerSubstitute.Received(LogLevel.Warning, null, eventId: 2045);
        _confluentConsumer.Received(1).Close();
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndLeaveGroup_WhenPauseFails()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        KafkaException exception = new(new Error(ErrorCode.Local_Fail));
        _confluentConsumer.When(native => native.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(_ => throw exception);

        await consumer.DisconnectAsync();

        _loggerSubstitute.Received(LogLevel.Warning, typeof(KafkaException), eventId: 2044, exceptionMessage: exception.Message);
        _confluentConsumer.Received(1).Unsubscribe();
        _confluentConsumer.Received(1).Close();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndClose_WhenUnsubscribeFails()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        KafkaException exception = new(new Error(ErrorCode.Local_Fail));
        ConcurrentQueue<string> nativeCalls = [];

        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ =>
        {
            nativeCalls.Enqueue("Unsubscribe");
            throw exception;
        });

        // The consume loop polls until the disconnect stops it
        _confluentConsumer.When(native => native.Consume(Arg.Any<TimeSpan>())).Do(_ =>
        {
            if (nativeCalls.Contains("Unsubscribe"))
                nativeCalls.Enqueue("Consume");
        });

        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));

        await consumer.DisconnectAsync();

        _loggerSubstitute.Received(LogLevel.Warning, typeof(KafkaException), eventId: 2044, exceptionMessage: exception.Message);
        nativeCalls.ShouldBe(["Unsubscribe", "Close"]);
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldLogPollErrorAndStopLeavingGroupOnlyIfFatal(bool fatal)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        KafkaException exception = new(new Error(ErrorCode.Local_Fail, "poll failed", fatal));
        ConcurrentQueue<string> nativeCalls = [];
        List<TopicPartition> assignment = [new("topic", 0)];

        _confluentConsumer.Assignment.Returns(_ => assignment);
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns<ConsumeResult<byte[]?, byte[]?>?>(_ =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.Contains("Unsubscribe"))
                return null;

            nativeCalls.Enqueue("Consume");

            if (nativeCalls.Count(call => call == "Consume") == 1)
                throw exception;

            assignment.Clear();
            return null;
        });

        await consumer.DisconnectAsync();

        _loggerSubstitute.Received(LogLevel.Warning, typeof(KafkaException), eventId: 2044, exceptionMessage: exception.Message);
        nativeCalls.Count(call => call == "Consume").ShouldBe(fatal ? 1 : 2);
        _confluentConsumer.Received(1).Close();
    }

    [Fact]
    public async Task ConnectAsync_ShouldAssignPartitionsFromProvider_WhenPartitionOffsetsProviderIsSet()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.GetMetadata("topic1", TimeSpan.FromSeconds(42)).Returns(GetMetadata("topic1", 0, 1));
        adminClient.GetMetadata("topic2", TimeSpan.FromSeconds(42)).Returns(GetMetadata("topic2", 0, 1, 2));
        _adminClientFactory.GetClient(Arg.Any<AdminClientConfig>()).Returns(adminClient);
        List<IReadOnlyCollection<TopicPartition>> availablePartitions = [];
        KafkaConsumerConfiguration configuration = new()
        {
            BootstrapServers = "PLAINTEXT://test:9092",
            GetMetadataTimeout = TimeSpan.FromSeconds(42),
            Endpoints = new[]
            {
                GetProviderEndpointConfiguration(
                    "topic1",
                    partitions =>
                    {
                        availablePartitions.Add(partitions);
                        return [new TopicPartitionOffset("topic1", 1, 42)];
                    }),
                GetProviderEndpointConfiguration(
                    "topic2",
                    partitions =>
                    {
                        availablePartitions.Add(partitions);
                        return [new TopicPartitionOffset("topic2", 0, Offset.Beginning), new TopicPartitionOffset("topic2", 2, Offset.End)];
                    })
            }.AsValueReadOnlyCollection()
        };
        await using ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);
        consumer.Consumer = GetKafkaConsumer(consumer);

        await consumer.ConnectAsync();

        availablePartitions.Count.ShouldBe(2);
        availablePartitions[0].ShouldBe([new TopicPartition("topic1", 0), new TopicPartition("topic1", 1)]);
        availablePartitions[1].ShouldBe([new TopicPartition("topic2", 0), new TopicPartition("topic2", 1), new TopicPartition("topic2", 2)]);
        _confluentConsumer.Received(1).Assign(
            Arg.Is<IEnumerable<TopicPartitionOffset>>(enumerable =>
                enumerable.SequenceEqual(
                    new[]
                    {
                        new TopicPartitionOffset("topic1", 1, 42),
                        new TopicPartitionOffset("topic2", 0, Offset.Beginning),
                        new TopicPartitionOffset("topic2", 2, Offset.End)
                    })));
        _confluentConsumer.DidNotReceive().Subscribe(Arg.Any<IEnumerable<string>>());
        _loggerSubstitute.Received(LogLevel.Information, null, "Assigned partition topic2[2]@-1 | ConsumerName: test", 2031);

        // The admin client is created once and released after the assignment
        _adminClientFactory.Received(1).GetClient(Arg.Is<AdminClientConfig>(config => config.BootstrapServers == "PLAINTEXT://test:9092"));
        adminClient.Received(1).Dispose();
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisposeAdminClientAndConsumerAndThrow_WhenPartitionOffsetsProviderFails()
    {
        _confluentConsumer.Assignment.Returns([new TopicPartition("topic1", 0)]);
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.GetMetadata("topic1", Arg.Any<TimeSpan>()).Returns(GetMetadata("topic1", 0));
        _adminClientFactory.GetClient(Arg.Any<AdminClientConfig>()).Returns(adminClient);
        InvalidOperationException exception = new("provider failed");
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[]
            {
                GetProviderEndpointConfiguration("topic1", _ => throw exception)
            }.AsValueReadOnlyCollection()
        };
        ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);
        consumer.Consumer = GetKafkaConsumer(consumer);

        Func<Task> act = () => consumer.ConnectAsync().AsTask();

        (await act.ShouldThrowAsync<InvalidOperationException>()).ShouldBeSameAs(exception);
        adminClient.Received(1).Dispose();
        _confluentConsumer.DidNotReceive().Assign(Arg.Any<IEnumerable<TopicPartitionOffset>>());
        _confluentConsumer.Received(1).Dispose();
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConnectAsync_ShouldDisposeConsumerAndThrow_WhenSubscribeFails()
    {
        _confluentConsumer.Assignment.Returns([new TopicPartition("topic1", 0)]);
        InvalidOperationException exception = new("subscribe failed");
        _confluentConsumer.When(native => native.Subscribe(Arg.Any<IEnumerable<string>>())).Do(_ => throw exception);
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("topic1", Partition.Any, Offset.Unset)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };
        ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);

        Func<Task> act = () => consumer.ConnectAsync().AsTask();

        (await act.ShouldThrowAsync<InvalidOperationException>()).ShouldBeSameAs(exception);
        _confluentConsumer.Received(1).Dispose();
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConnectAsync_ShouldLetConsumerReadStaticAssignment()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(staticAssignment: true);
        await WaitForPollAsync();

        consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        await consumer.ReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitForPollAsync();

        consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotLetConsumerReadPartitionsOfPreviousClient()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        consumer.Consumer.ResetAssignment([new TopicPartitionOffset("topic", 0, Offset.Unset)]);

        await consumer.ReconnectAsync().AsTask().WaitAsync(Timeout);
        await WaitForPollAsync();

        consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldConsumeAgain_WhenHandlersAndCloseAlwaysFail(bool isReconnecting)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(staticAssignment: true);
        _confluentConsumer.When(native => native.Close()).Do(_ => throw new KafkaException(new Error(ErrorCode.Local_Fail)));
        consumer.Disconnecting.AddHandler(_ => throw new NotSupportedException("Disconnecting handler failed."));
        consumer.Disconnected.AddHandler(_ => throw new FormatException("Disconnected handler failed."));

        if (isReconnecting)
        {
            await consumer.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            AggregateException exception = await Should.ThrowAsync<AggregateException>(() =>
                consumer.DisconnectAsync().AsTask().WaitAsync(Timeout));
            exception.InnerExceptions.Select(failure => failure.GetType())
                .ShouldBe([typeof(NotSupportedException), typeof(KafkaException), typeof(FormatException)]);
            consumer.Status.ShouldBe(ClientStatus.Disconnected);
            consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

            await consumer.ConnectAsync().AsTask().WaitAsync(Timeout);
        }

        await WaitForPollAsync();
        consumer.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        _consumerBuilder.Received(2).Build();
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The client is closed before being disposed")]
    public async Task ConnectAsync_ShouldNotLetConsumerReadPartitionsAssignedByPreviousClose_WhenCloseFailed()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        _confluentConsumer.When(native => native.Close()).Do(Callback.First(_ =>
        {
            consumer.Consumer.OnPartitionsAssigned([new TopicPartitionOffset("topic", 0, Offset.Unset)]);

            throw new KafkaException(new Error(ErrorCode.Local_Fail));
        }));

        await Should.ThrowAsync<KafkaException>(() => consumer.DisconnectAsync().AsTask().WaitAsync(Timeout));
        await consumer.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await consumer.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitForPollAsync();

        consumer.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Fact]
    public async Task ConnectAsync_ShouldCloseAndDisposeConsumer_WhenInitializedAndDisconnectingHandlersFail()
    {
        IConsumer<byte[]?, byte[]?> confluentConsumer2 = Substitute.For<IConsumer<byte[]?, byte[]?>>();
        confluentConsumer2.Assignment.Returns(_ => []);
        _consumerBuilder.Build().Returns(_confluentConsumer, confluentConsumer2);
        KafkaConsumerConfiguration configuration = new()
        {
            GroupId = "group",
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };
        await using ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);
        consumer.Consumer = GetKafkaConsumer(consumer);
        int initializedCount = 0;
        int disconnectingCount = 0;

        consumer.Initialized.AddHandler(_ => Interlocked.Increment(ref initializedCount) == 1
            ? throw new InvalidOperationException("Initialized handler failed.")
            : ValueTask.CompletedTask);

        consumer.Disconnecting.AddHandler(_ => Interlocked.Increment(ref disconnectingCount) == 1
            ? throw new NotSupportedException("Disconnecting handler failed.")
            : ValueTask.CompletedTask);

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(() => consumer.ConnectAsync().AsTask());
        exception.Message.ShouldBe("Initialized handler failed.");
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        _confluentConsumer.Received(1).Close();
        _confluentConsumer.Received(1).Dispose();

        await consumer.ConnectAsync();

        _confluentConsumer.Received(1).Dispose();
        confluentConsumer2.DidNotReceive().Dispose();
        _consumerBuilder.Received(2).Build();
    }

    [Fact]
    public void Assignment_ShouldReturnEmptyList_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        consumer.Assignment.ShouldBeEmpty();
    }

    [Fact]
    public async Task Assignment_ShouldReturnConfluentConsumerAssignment_WhenConnected()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        List<TopicPartition> assignment = [new("topic", 0), new("topic", 1)];
        _confluentConsumer.Assignment.Returns(_ => assignment);

        consumer.Assignment.ShouldBe(assignment);

        // Released, so that the disconnect doesn't wait for the leave group timeout
        assignment.Clear();
    }

    [Fact]
    public void Consumer_ShouldThrow_WhenNotInitialized()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => _ = consumer.Consumer;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not initialized yet.");
    }

    [Fact]
    public void GetConsumerGroupMetadata_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.GetConsumerGroupMetadata();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task GetConsumerGroupMetadata_ShouldReturnConfluentConsumerGroupMetadata()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        IConsumerGroupMetadata groupMetadata = Substitute.For<IConsumerGroupMetadata>();
        _confluentConsumer.ConsumerGroupMetadata.Returns(groupMetadata);

        consumer.GetConsumerGroupMetadata().ShouldBeSameAs(groupMetadata);
    }

    [Fact]
    public async Task Consume_ShouldReturnConfluentConsumerResult()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        ConsumeResult<byte[]?, byte[]?> consumeResult = new();
        _confluentConsumer.Consume(TimeSpan.FromSeconds(42)).Returns(consumeResult);

        consumer.Consume(TimeSpan.FromSeconds(42)).ShouldBeSameAs(consumeResult);
    }

    // The consume loop is stopped by a Disconnecting handler: it mustn't log a failure if it polls before
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the consumer is disposed")]
    public async Task Consume_ShouldReturnConfluentConsumerResult_WhenDisconnecting()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        ConsumeResult<byte[]?, byte[]?> consumeResult = new();
        _confluentConsumer.Consume(TimeSpan.FromSeconds(42)).Returns(consumeResult);
        ConsumeResult<byte[]?, byte[]?>? resultWhileDisconnecting = null;
        consumer.Disconnecting.AddHandler(_ =>
        {
            consumer.Status.ShouldBe(ClientStatus.Disconnecting);
            resultWhileDisconnecting = consumer.Consume(TimeSpan.FromSeconds(42));

            return ValueTask.CompletedTask;
        });

        await consumer.DisconnectAsync();

        resultWhileDisconnecting.ShouldBeSameAs(consumeResult);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The assertion delegate is invoked before the consumer is disposed")]
    public async Task Consume_ShouldThrow_WhenClientIsReleasedAfterCloseFailed()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        _confluentConsumer.When(native => native.Close()).Do(_ => throw new KafkaException(new Error(ErrorCode.Local_Fail)));
        await Should.ThrowAsync<KafkaException>(() => consumer.DisconnectAsync().AsTask());
        _confluentConsumer.ClearReceivedCalls();

        Action act = () => consumer.Consume(TimeSpan.Zero);

        consumer.Status.ShouldBe(ClientStatus.Disconnected);
        act.ShouldThrow<InvalidOperationException>();
        _confluentConsumer.DidNotReceive().Consume(Arg.Any<TimeSpan>());
    }

    [Fact]
    public void Seek_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.Seek(new TopicPartitionOffset("topic", 0, 42));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task Seek_ShouldSeekConfluentConsumer()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionOffset offset = new("topic", 0, 42);

        consumer.Seek(offset);

        _confluentConsumer.Received(1).Seek(offset);
    }

    [Fact]
    public void Pause_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.Pause([new TopicPartition("topic", 0)]);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task Pause_ShouldPauseConfluentConsumer()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartition[] partitions = [new("topic", 0), new("topic", 1)];

        consumer.Pause(partitions);

        _confluentConsumer.Received(1).Pause(partitions);
    }

    [Fact]
    public void Resume_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.Resume([new TopicPartition("topic", 0)]);

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task Resume_ShouldResumeConfluentConsumer()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartition[] partitions = [new("topic", 0), new("topic", 1)];

        consumer.Resume(partitions);

        _confluentConsumer.Received(1).Resume(partitions);
    }

    [Fact]
    public void OffsetsForTimes_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.OffsetsForTimes([new TopicPartitionTimestamp("topic", 0, new Timestamp(DateTime.UtcNow))], TimeSpan.FromSeconds(1));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task OffsetsForTimes_ShouldReturnConfluentConsumerOffsets()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartitionTimestamp[] timestamps = [new("topic", 0, new Timestamp(DateTime.UtcNow))];
        List<TopicPartitionOffset> offsets = [new("topic", 0, 42)];
        _confluentConsumer.OffsetsForTimes(ArgIsSequence(timestamps), TimeSpan.FromSeconds(3)).Returns(offsets);

        consumer.OffsetsForTimes(timestamps, TimeSpan.FromSeconds(3)).ShouldBeSameAs(offsets);
    }

    // The disconnection waits for the native call to complete
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The task is awaited before the consumer is disposed")]
    public async Task CommitAndOffsetsForTimes_ShouldEnumerateCollectionBeforeCallingConfluentConsumer(bool commit)
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        _confluentConsumer.When(native => native.Commit(Arg.Any<IEnumerable<TopicPartitionOffset>>()))
            .Do(call => _ = call.Arg<IEnumerable<TopicPartitionOffset>>().ToList());
        _confluentConsumer.OffsetsForTimes(Arg.Any<IEnumerable<TopicPartitionTimestamp>>(), Arg.Any<TimeSpan>())
            .Returns(call => [.. call.Arg<IEnumerable<TopicPartitionTimestamp>>().Select(_ => new TopicPartitionOffset("topic", 0, 1))]);
        TopicPartitionOffset offset = new("topic", 0, 1);
        TopicPartitionTimestamp timestamp = new("topic", 0, new Timestamp(DateTime.UtcNow));

        Task call = Task.Run(() =>
        {
            if (commit)
                consumer.Commit(new DisconnectingCollection<TopicPartitionOffset>(consumer, offset));
            else
                consumer.OffsetsForTimes(new DisconnectingCollection<TopicPartitionTimestamp>(consumer, timestamp), TimeSpan.FromSeconds(1));
        });

        await Should.ThrowAsync<InvalidOperationException>(() => call.WaitAsync(Timeout + Timeout));
        consumer.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public void GetPosition_ShouldThrow_WhenNotConnected()
    {
        ConfluentConsumerWrapper consumer = GetConsumer();

        Action act = () => consumer.GetPosition(new TopicPartition("topic", 0));

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The consumer is not connected.");
    }

    [Fact]
    public async Task GetPosition_ShouldReturnConfluentConsumerPosition()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartition topicPartition = new("topic", 0);
        _confluentConsumer.Position(topicPartition).Returns(new Offset(42));

        consumer.GetPosition(topicPartition).ShouldBe(new Offset(42));
    }

    // The consume loop, which is awaited before closing the client, can still have to handle the last polled record
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler runs before the consumer is disposed")]
    public async Task DisconnectAsync_ShouldLetHandlersUsePositionAndSeekAndPause()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync();
        TopicPartition topicPartition = new("topic", 0);
        TopicPartition[] partitions = [topicPartition];
        TopicPartitionOffset offset = new("topic", 0, 42);
        _confluentConsumer.Position(topicPartition).Returns(new Offset(42));
        Offset position = Offset.Unset;

        consumer.Disconnecting.AddHandler(_ =>
        {
            position = consumer.GetPosition(topicPartition);
            consumer.Pause(partitions);
            consumer.Seek(offset);

            return ValueTask.CompletedTask;
        });

        await consumer.DisconnectAsync();

        position.ShouldBe(new Offset(42));
        _confluentConsumer.Received(1).Pause(partitions);
        _confluentConsumer.Received(1).Seek(offset);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldPollWithPollingTimeout_WhenShorterThanLeaveGroupPollTimeout()
    {
        await using ConfluentConsumerWrapper consumer = await GetConnectedConsumerAsync(pollingTimeout: TimeSpan.FromMilliseconds(10));
        List<TopicPartition> assignment = [new("topic", 0)];
        ConcurrentQueue<string> nativeCalls = [];

        _confluentConsumer.Assignment.Returns(_ => assignment);
        _confluentConsumer.When(native => native.Unsubscribe()).Do(_ => nativeCalls.Enqueue("Unsubscribe"));
        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns<ConsumeResult<byte[]?, byte[]?>?>(call =>
        {
            // The consume loop polls until the disconnect stops it
            if (!nativeCalls.Contains("Unsubscribe"))
                return null;

            nativeCalls.Enqueue($"Consume {call.Arg<TimeSpan>().TotalMilliseconds}");

            if (nativeCalls.Count(nativeCall => nativeCall.StartsWith("Consume", StringComparison.Ordinal)) == 2)
                assignment.Clear();

            return null;
        });

        await consumer.DisconnectAsync();

        nativeCalls.ShouldBe(["Unsubscribe", "Consume 0", "Consume 10", "Close"]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Assigned before the client is connected")]
    public async Task ConnectAsync_ShouldWaitForLookupBeforeDisposingClient_WhenAssignmentFails()
    {
        IAdminClient adminClient = Substitute.For<IAdminClient>();
        adminClient.GetMetadata("topic1", Arg.Any<TimeSpan>()).Returns(GetMetadata("topic1", 0));
        _adminClientFactory.GetClient(Arg.Any<AdminClientConfig>()).Returns(adminClient);
        ConcurrentQueue<string> nativeCalls = [];
        TaskCompletionSource lookupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lookupReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _confluentConsumer.OffsetsForTimes(Arg.Any<IEnumerable<TopicPartitionTimestamp>>(), Arg.Any<TimeSpan>()).Returns(_ =>
        {
            lookupStarted.SetResult();
            lookupReleased.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            nativeCalls.Enqueue("lookup completed");

            return [];
        });
        _confluentConsumer.When(confluentConsumer => confluentConsumer.Dispose()).Do(_ => nativeCalls.Enqueue("disposed"));

        PropertyInfo statusProperty = typeof(BrokerClient).GetProperty(nameof(BrokerClient.Status))!;
        ConfluentConsumerWrapper? consumer = null;
        Task? lookup = null;
        KafkaConsumerConfiguration configuration = new()
        {
            Endpoints = new[] { GetProviderEndpointConfiguration("topic1", _ => FailDuringLookup()) }.AsValueReadOnlyCollection()
        };
        consumer = new ConfluentConsumerWrapper(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);
        consumer.Consumer = GetKafkaConsumer(consumer);

        IEnumerable<TopicPartitionOffset> FailDuringLookup()
        {
            // Stands for a call that checked the status before the client was disconnected and connected again
            object status = statusProperty.GetValue(consumer)!;
            statusProperty.SetValue(consumer, ClientStatus.Initialized);
            lookup = Task.Run(() => consumer!.OffsetsForTimes([], TimeSpan.FromSeconds(1)));
            lookupStarted.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            statusProperty.SetValue(consumer, status);

            throw new InvalidOperationException("test");
        }

        Task connecting = Task.Run(() => consumer.ConnectAsync().AsTask());

        await lookupStarted.Task.WaitAsync(Timeout);
        await Task.Delay(100);
        nativeCalls.ShouldBeEmpty();

        lookupReleased.SetResult();
        await Should.ThrowAsync<InvalidOperationException>(() => connecting.WaitAsync(Timeout));
        await lookup.ShouldNotBeNull().WaitAsync(Timeout);

        nativeCalls.ShouldBe(["lookup completed", "disposed"]);
    }

    private static IEnumerable<T> ArgIsSequence<T>(IEnumerable<T> expected) =>
        Arg.Is<IEnumerable<T>>(actual => actual.SequenceEqual(expected));

    private static bool IsRefusingCalls(ConfluentConsumerWrapper consumer)
    {
        try
        {
            consumer.StoreOffset(new TopicPartitionOffset("topic", 0, 2));
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static Metadata GetMetadata(string topic, params int[] partitions) =>
        new(
            [],
            [
                new TopicMetadata(
                    topic,
                    [.. partitions.Select(partition => new PartitionMetadata(partition, 0, [], [], new Error(ErrorCode.NoError)))],
                    new Error(ErrorCode.NoError))
            ],
            0,
            "broker");

    private static KafkaConsumerEndpointConfiguration GetProviderEndpointConfiguration(
        string topic,
        Func<IReadOnlyCollection<TopicPartition>, IEnumerable<TopicPartitionOffset>> partitionOffsetsProvider) =>
        new()
        {
            TopicPartitions = new[]
            {
                new TopicPartitionOffset(topic, Partition.Any, Offset.Unset)
            }.AsValueReadOnlyCollection(),
            PartitionOffsetsProvider = partitions => ValueTask.FromResult(partitionOffsetsProvider(partitions))
        };

    private KafkaConsumer GetKafkaConsumer(IConfluentConsumerWrapper consumerWrapper, KafkaConsumerConfiguration? configuration = null) => new(
        "test",
        consumerWrapper,
        configuration ?? new KafkaConsumerConfiguration(),
        Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
        _consumerCallbacksInvoker,
        Substitute.For<IKafkaOffsetStoreFactory>(),
        ServiceProviderHelper.GetSubstitute(),
        Substitute.For<ISilverbackLogger<KafkaConsumer>>());

    // The consumer reads the assigned partitions, and is therefore connected, right before the first poll
    private async Task WaitForPollAsync()
    {
        int initialCount = CountPolls();
        await AsyncTestingUtil.WaitAsync(() => CountPolls() > initialCount, Timeout);
        CountPolls().ShouldBeGreaterThan(initialCount);

        int CountPolls() => _confluentConsumer.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IConsumer<,>.Consume));
    }

    // Of the message at the offset 0 of the statically assigned partition
    private async Task ConsumeAndStoreOffsetAsync(ConfluentConsumerWrapper consumer)
    {
        bool isConsumed = false;
        _confluentConsumer.Consume(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            if (isConsumed)
                return null;

            isConsumed = true;
            return new ConsumeResult<byte[]?, byte[]?>
            {
                TopicPartitionOffset = new TopicPartitionOffset("topic", 0, 0),
                Message = new Message<byte[]?, byte[]?> { Headers = [] }
            };
        });

        await consumer.Consumer.StartAsync();
        await AsyncTestingUtil.WaitAsync(
            async () =>
            {
                await consumer.Consumer.CommitAsync(new KafkaOffset("topic", 0, 0));
                return _confluentConsumer.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IConsumer<,>.StoreOffset));
            },
            Timeout);
        _confluentConsumer.Received(1).StoreOffset(new TopicPartitionOffset("topic", 0, 1));
    }

    private async Task<ConfluentConsumerWrapper> GetConnectedConsumerAsync(
        bool enableAutoCommit = true,
        bool commitOffsets = true,
        bool staticAssignment = false,
        GroupProtocol? groupProtocol = null,
        PartitionAssignmentStrategy? partitionAssignmentStrategy = null,
        string? groupInstanceId = null,
        TimeSpan? pollingTimeout = null,
        int commitOffsetEach = 1)
    {
        KafkaConsumerConfiguration configuration = new()
        {
            GroupId = "group",
            GroupProtocol = groupProtocol,
            PartitionAssignmentStrategy = partitionAssignmentStrategy,
            GroupInstanceId = groupInstanceId,
            EnableAutoCommit = enableAutoCommit,
            CommitOffsetEach = enableAutoCommit || !commitOffsets ? null : commitOffsetEach,
            CommitOffsets = commitOffsets,
            PollingTimeout = pollingTimeout ?? TimeSpan.FromMilliseconds(100),
            Endpoints = new[]
            {
                new KafkaConsumerEndpointConfiguration
                {
                    TopicPartitions = new[]
                    {
                        new TopicPartitionOffset("topic", staticAssignment ? 0 : Partition.Any, Offset.Unset)
                    }.AsValueReadOnlyCollection()
                }
            }.AsValueReadOnlyCollection()
        };
        ConfluentConsumerWrapper consumer = new(
            "test",
            _consumerBuilder,
            configuration,
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);
        consumer.Consumer = GetKafkaConsumer(consumer, configuration);

        await consumer.ConnectAsync();

        return consumer;
    }

    private ConfluentConsumerWrapper GetConsumer() =>
        new(
            "test",
            _consumerBuilder,
            new KafkaConsumerConfiguration(),
            _adminClientFactory,
            _callbacksInvoker,
            _offsetStoreFactory,
            _serviceProvider,
            TimeProvider.System,
            _logger);

    private void RecordPauseAndClose(ConcurrentQueue<string> nativeCalls)
    {
        _confluentConsumer.When(native => native.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
        {
            IEnumerable<int> partitions = call.Arg<IEnumerable<TopicPartition>>().Select(partition => partition.Partition.Value);
            nativeCalls.Enqueue($"Pause {string.Join(',', partitions)}");
        });

        _confluentConsumer.When(native => native.Close()).Do(_ => nativeCalls.Enqueue("Close"));
    }

    private sealed class DisconnectingCollection<T> : IReadOnlyCollection<T>
    {
        private readonly ConfluentConsumerWrapper _consumer;

        private readonly T _item;

        public DisconnectingCollection(ConfluentConsumerWrapper consumer, T item)
        {
            _consumer = consumer;
            _item = item;
        }

        public int Count => 1;

        public IEnumerator<T> GetEnumerator()
        {
            // On another thread, for the timeout to apply also to the synchronous part
            Task.Run(() => _consumer.DisconnectAsync().AsTask()).WaitAsync(Timeout).GetAwaiter().GetResult();
            yield return _item;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
