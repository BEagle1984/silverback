// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Tests.Logging;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

[SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The commits and the callbacks are over before the disposal")]
public sealed class OffsetsCommitterTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly TopicPartition Partition0 = new("topic", 0);

    private static readonly TopicPartition Partition1 = new("topic", 1);

    private readonly IConfluentConsumerWrapper _client = Substitute.For<IConfluentConsumerWrapper>();

    private readonly IBrokerClientCallbacksInvoker _callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();

    private readonly LoggerSubstitute<KafkaConsumer> _loggerSubstitute;

    private readonly System.Threading.Lock _assignmentLock = new();

    private readonly ConcurrentQueue<string> _commits = [];

    private readonly ConcurrentQueue<CommittedOffsets> _notifications = [];

    private readonly List<KafkaConsumer> _consumers = [];

    private Func<string, CommittedOffsets?> _onCommit = _ => null;

    private Action<CommittedOffsets> _onNotify = _ => { };

    private Task _callbackCompletion = Task.CompletedTask;

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public OffsetsCommitterTests()
    {
        _loggerSubstitute = new LoggerSubstitute<KafkaConsumer>(LogLevel.Trace);
        _client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        _client.Initializing.Returns(new AsyncEvent<BrokerClient>());
        _client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        _client.Commit(Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>()).Returns(call =>
            CommitToBroker(Describe(call.Arg<IReadOnlyCollection<TopicPartitionOffset>>())));

        IKafkaOffsetCommittedCallback callback = Substitute.For<IKafkaOffsetCommittedCallback>();
        callback.OnOffsetsCommittedAsync(Arg.Any<KafkaOffsetCommittedCallbackContext>()).Returns(call =>
        {
            _notifications.Enqueue(call.Arg<KafkaOffsetCommittedCallbackContext>().CommittedOffsets);
            _onNotify.Invoke(call.Arg<KafkaOffsetCommittedCallbackContext>().CommittedOffsets);

            return _callbackCompletion;
        });

        _callbacksInvoker.InvokeAsync(Arg.Any<Func<IKafkaOffsetCommittedCallback, Task>>())
            .Returns(call => new ValueTask(call.Arg<Func<IKafkaOffsetCommittedCallback, Task>>().Invoke(callback)));
    }

    public void Dispose() => _consumers.ForEach(consumer => consumer.Dispose());

    [Fact]
    public void Commit_ShouldIncludeOnlyUncommittedOffsets()
    {
        OffsetsCommitter committer = CreateCommitter();

        Store(committer, Partition0, 5);
        Store(committer, Partition1, 3);
        committer.Commit();
        Store(committer, Partition0, 6);
        committer.Commit();

        _commits.ShouldBe(["0@5 1@3", "0@6"]);
    }

    [Fact]
    public void Commit_ShouldNotIncludeCommittedOffsets_WhenAnotherPartitionGoesBack()
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        Store(committer, Partition1, 3);
        committer.Commit();

        Store(committer, Partition1, 1);
        committer.Commit();

        _commits.ShouldBe(["0@5 1@3", "1@1"]);
    }

    [Fact]
    public void Commit_ShouldIncludeLastStoredOffset_WhenItGoesBackThenAdvances()
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        committer.Commit();

        Store(committer, Partition0, 1);
        Store(committer, Partition0, 2);
        committer.Commit();

        _commits.ShouldBe(["0@5", "0@2"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void Commit_ShouldIncludeOffset_WhenStoredDuringPreviousCommit(long offset)
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        _onCommit = _ =>
        {
            _onCommit = _ => null;
            Task.Run(() => Store(committer, Partition0, offset)).WaitAsync(Timeout).SafeWait();
            return null;
        };

        committer.Commit();
        committer.Commit();

        _commits.ShouldBe(["0@5", $"0@{offset}"]);
    }

    [Fact]
    public async Task Commit_ShouldNeitherCommitNorNotify_WhenNothingIsUncommitted()
    {
        OffsetsCommitter committer = CreateCommitter();
        committer.Commit();
        _commits.ShouldBeEmpty();

        Store(committer, Partition0, 5);
        committer.Commit();
        committer.Commit();
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@5"]);
        _notifications.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldDoNothing_WhenOffsetsCommitIsDisabledOrLeftToClient(bool isAutoCommitEnabled)
    {
        OffsetsCommitter committer = CreateCommitter(
            isAutoCommitEnabled
                ? new KafkaConsumerConfiguration { EnableAutoCommit = true }
                : new KafkaConsumerConfiguration { CommitOffsets = false });

        StoreAndRequest(committer, Partition0, 5);
        StoreAndRequest(committer, Partition0, 1);
        committer.Commit();
        committer.CommitAndRelease([Partition0]);
        await Task.Delay(50);

        _commits.ShouldBeEmpty();
        committer.WaitForNotificationsAsync().IsCompleted.ShouldBeTrue();
        _notifications.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldLogAndNotifyAndRepeatFailedOffsets_WhenItFails(bool isPartitionError)
    {
        Error error = new(ErrorCode.NotCoordinatorForGroup, "test reason");
        CommittedOffsets failure = isPartitionError
            ? new CommittedOffsets(
                [
                    new TopicPartitionOffsetError(new TopicPartitionOffset(Partition0, 5), null),
                    new TopicPartitionOffsetError(new TopicPartitionOffset(Partition1, 3), error)
                ],
                new Error(ErrorCode.Local_Partial))
            : new CommittedOffsets(null, error);
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        Store(committer, Partition1, 3);

        _onCommit = _ => failure;
        committer.Commit();
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);
        _onCommit = _ => null;
        committer.Commit();
        committer.Commit();
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@5 1@3", isPartitionError ? "1@3" : "0@5 1@3"]);
        _notifications.Select(Describe).ShouldBe(
            isPartitionError
                ? ["NoError: 0@5 1@3!NotCoordinatorForGroup", "NoError: 1@3"]
                : ["NotCoordinatorForGroup: 0@5!NotCoordinatorForGroup 1@3!NotCoordinatorForGroup", "NoError: 0@5 1@3"]);
        _loggerSubstitute.Received(
            LogLevel.Error,
            null,
            "Error occurred committing offset topic[1]@3: 'test reason' (16) | ConsumerName: test",
            2038);
        _loggerSubstitute.Received(
            LogLevel.Debug,
            null,
            "Successfully committed offset topic[1]@3 | ConsumerName: test",
            2037);
    }

    [Fact]
    public async Task Commit_ShouldLogAndRepeatOffsets_WhenClientThrows()
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        _onCommit = _ => throw new InvalidOperationException("The consumer is not connected.");

        committer.Commit();
        _onCommit = _ => null;
        committer.Commit();
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@5", "0@5"]);
        _notifications.Count.ShouldBe(1);
        _loggerSubstitute.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            eventId: 1033,
            exceptionMessage: "The consumer is not connected.");
    }

    [Fact]
    public async Task Commit_ShouldNotHoldAssignmentLock()
    {
        OffsetsCommitter committer = CreateCommitter();
        bool isAssignmentLockFree = false;
        _onCommit = _ =>
        {
            Task.Run(() => Store(committer, Partition0, 1)).WaitAsync(Timeout).SafeWait();
            isAssignmentLockFree = true;
            return null;
        };

        Store(committer, Partition0, 0);
        committer.Commit();
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        isAssignmentLockFree.ShouldBeTrue();
    }

    [Fact]
    public async Task RequestCommitCore_ShouldMergeRequestsMadeDuringCommit()
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return null;
        };

        StoreAndRequest(committer, Partition0, 1);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        StoreAndRequest(committer, Partition0, 2);
        StoreAndRequest(committer, Partition0, 3);
        commitReleased.Release(2);
        await WaitUntilAsync(() => _commits.Count == 2);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@1", "0@3"]);

        // The commits start again
        commitReleased.Release();
        StoreAndRequest(committer, Partition0, 4);
        await WaitUntilAsync(() => _commits.Count == 3);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@1", "0@3", "0@4"]);
    }

    [Fact]
    public async Task RequestCommitCore_ShouldNotWaitForCallback()
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim callbackStarted = new(0);
        using SemaphoreSlim callbackReleased = new(0);
        _onNotify = _ =>
        {
            callbackStarted.Release();
            callbackReleased.Wait(Timeout).ShouldBeTrue();
        };

        StoreAndRequest(committer, Partition0, 1);
        (await callbackStarted.WaitAsync(Timeout)).ShouldBeTrue();
        StoreAndRequest(committer, Partition0, 2);
        await WaitUntilAsync(() => _commits.Count == 2);
        StoreAndRequest(committer, Partition0, 3);
        await WaitUntilAsync(() => _commits.Count == 3);
        await Task.Run(committer.WaitForCommitInProgress).WaitAsync(Timeout);

        _notifications.Count.ShouldBe(1);

        callbackReleased.Release(2);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.ShouldBe(["0@1", "0@2", "0@3"]);
        _notifications.Select(Describe).ShouldBe(["NoError: 0@1", "NoError: 0@3"]);
    }

    [Fact]
    public async Task RequestCommitCore_ShouldNotLeakExecutionContext()
    {
        OffsetsCommitter committer = CreateCommitter();
        AsyncLocal<string> asyncLocal = new();
        ConcurrentQueue<string?> values = [];
        _onCommit = _ =>
        {
            values.Enqueue(asyncLocal.Value);
            return null;
        };
        _onNotify = _ => values.Enqueue(asyncLocal.Value);

        asyncLocal.Value = "processing";
        StoreAndRequest(committer, Partition0, 1);
        await WaitUntilAsync(() => values.Count == 2);

        values.ShouldBe([null, null]);
    }

    [Fact]
    public async Task RequestCommitCore_ShouldCommitAgain_WhenClientThrew()
    {
        OffsetsCommitter committer = CreateCommitter();
        _onCommit = _ => throw new InvalidOperationException("The consumer is not connected.");

        StoreAndRequest(committer, Partition0, 1);
        await WaitUntilAsync(() => _commits.Count == 1);
        _onCommit = _ => null;
        StoreAndRequest(committer, Partition0, 2);
        await WaitUntilAsync(() => _commits.Count == 2);

        _commits.ShouldBe(["0@1", "0@2"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_ShouldTakeOverRequestMadeDuringPreviousCommit(bool isFailing)
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return isFailing ? new CommittedOffsets(null, new Error(ErrorCode.RequestTimedOut)) : null;
        };
        StoreAndRequest(committer, Partition0, 1);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        StoreAndRequest(committer, Partition0, 2);

        Thread finalCommit = new(committer.Commit) { IsBackground = true };
        finalCommit.Start();
        await WaitUntilAsync(() => finalCommit.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
        commitReleased.Release(3);
        finalCommit.Join(Timeout).ShouldBeTrue();

        // Not even if the final commit failed
        await Task.Delay(50);
        _commits.ShouldBe(["0@1", "0@2"]);

        // The commits aren't stuck
        commitReleased.Release();
        StoreAndRequest(committer, Partition0, 3);
        await WaitUntilAsync(() => _commits.Count == 3);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _commits.Last().ShouldBe("0@3");
    }

    [Fact]
    public async Task Commit_ShouldTakeOverRequestThatIsWaitingForPreviousFinalCommit()
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return new CommittedOffsets(null, new Error(ErrorCode.RequestTimedOut));
        };
        Store(committer, Partition0, 1);
        Task previousCommit = Task.Run(committer.Commit);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();

        // For the committing task to be waiting for the lock too
        StoreAndRequest(committer, Partition0, 2);
        await Task.Delay(50);

        Thread finalCommit = new(committer.Commit) { IsBackground = true };
        finalCommit.Start();
        await WaitUntilAsync(() => finalCommit.ThreadState.HasFlag(ThreadState.WaitSleepJoin));
        commitReleased.Release(3);
        finalCommit.Join(Timeout).ShouldBeTrue();
        await previousCommit.WaitAsync(Timeout);
        await Task.Delay(50);

        _commits.ShouldBe(["0@1", "0@2"]);
    }

    [Fact]
    public async Task RequestCommitCore_ShouldNotCommit_WhenAllPartitionsAreReleased()
    {
        OffsetsCommitter committer = CreateCommitter();

        lock (_assignmentLock)
        {
            committer.OnOffsetStoredCore(new TopicPartitionOffset(Partition0, 1));
            committer.RequestCommitCore();
            committer.ReleaseCore([Partition0]);
        }

        await Task.Delay(50);
        _commits.ShouldBeEmpty();

        StoreAndRequest(committer, Partition1, 7);
        await WaitUntilAsync(() => !_commits.IsEmpty);
        _commits.ShouldBe(["1@7"]);
    }

    [Fact]
    public async Task OnOffsetStoredCore_ShouldNotRequestCommit_WhenAutoCommitIsDisabled()
    {
        OffsetsCommitter committer = CreateCommitter();

        Store(committer, Partition0, 5);

        await Task.Delay(50);
        _commits.ShouldBeEmpty();
    }

    [Fact]
    public void CommitAndRelease_ShouldCommitThenExcludePartitions()
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);
        Store(committer, Partition1, 3);

        committer.CommitAndRelease([Partition0]);
        Store(committer, Partition1, 1);
        committer.Commit();

        _commits.ShouldBe(["0@5 1@3", "1@1"]);
    }

    [Fact]
    [SuppressMessage("Major Code Smell", "S2925:\"Thread.Sleep\" should not be used in tests", Justification = "The commit is synchronous")]
    public async Task CommitAndRelease_ShouldExcludePartitionsFromCommitRequestedDuringFinalOne()
    {
        for (int i = 0; i < 3; i++)
        {
            _commits.Clear();
            _onCommit = _ => null;
            OffsetsCommitter committer = CreateCommitter();
            Store(committer, Partition0, 5);
            Store(committer, Partition1, 3);
            int commitsCount = 0;
            _onCommit = _ =>
            {
                if (Interlocked.Increment(ref commitsCount) > 1)
                    return null;

                // Failed, for the released partition to be uncommitted
                Task.Run(() => StoreAndRequest(committer, Partition1, 4)).WaitAsync(Timeout).SafeWait();

                // For the committing task to wait for the lock long enough to be the next one to get it, if it were released
                Thread.Sleep(200);

                return new CommittedOffsets(null, new Error(ErrorCode.RequestTimedOut));
            };

            committer.CommitAndRelease([Partition0]);
            await WaitUntilAsync(() => _commits.Count == 2);

            _commits.ShouldBe(["0@5 1@3", "1@4"]);
        }
    }

    [Fact]
    public async Task CommitAndRelease_ShouldWaitForCommitInProgressAndExcludePartitionFromQueuedOne()
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return null;
        };

        StoreAndRequest(committer, Partition0, 5);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        Store(committer, Partition1, 3);
        Task release = Task.Run(() => committer.CommitAndRelease([Partition0]));

        // Neither the final commit nor the release can overtake the commit in progress
        (await commitStarted.WaitAsync(TimeSpan.FromMilliseconds(100))).ShouldBeFalse();
        release.IsCompleted.ShouldBeFalse();

        commitReleased.Release();
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        commitReleased.Release();
        await release.WaitAsync(Timeout);

        commitReleased.Release();
        StoreAndRequest(committer, Partition1, 1);
        await WaitUntilAsync(() => _commits.Count == 3);

        _commits.ShouldBe(["0@5", "1@3", "1@1"]);
    }

    [Fact]
    public async Task WaitForCommitInProgress_ShouldReturnOnlyOnceCommitIsCompleted()
    {
        OffsetsCommitter committer = CreateCommitter();
        committer.WaitForCommitInProgress();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return null;
        };

        StoreAndRequest(committer, Partition0, 5);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        Task wait = Task.Run(committer.WaitForCommitInProgress);

        await Should.ThrowAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromMilliseconds(100)));

        commitReleased.Release();
        await wait.WaitAsync(Timeout);
    }

    [Fact]
    public void ResetCore_ShouldForgetStoredOffsets()
    {
        OffsetsCommitter committer = CreateCommitter();
        Store(committer, Partition0, 5);

        lock (_assignmentLock)
        {
            committer.ResetCore();
        }

        Store(committer, Partition1, 3);
        committer.Commit();

        _commits.ShouldBe(["1@3"]);
    }

    [Fact]
    public async Task WaitForNotificationsAsync_ShouldIncludeCommitInProgress()
    {
        OffsetsCommitter committer = CreateCommitter();
        using SemaphoreSlim commitStarted = new(0);
        using SemaphoreSlim commitReleased = new(0);
        _onCommit = _ =>
        {
            commitStarted.Release();
            commitReleased.Wait(Timeout).ShouldBeTrue();
            return null;
        };

        StoreAndRequest(committer, Partition0, 5);
        (await commitStarted.WaitAsync(Timeout)).ShouldBeTrue();
        Task wait = Task.Run(committer.WaitForNotificationsAsync);

        await Should.ThrowAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromMilliseconds(100)));

        commitReleased.Release();
        await wait.WaitAsync(Timeout);

        _notifications.Select(Describe).ShouldBe(["NoError: 0@5"]);
    }

    [Fact]
    public async Task WaitForNotificationsAsync_ShouldWaitForAsynchronousCallback()
    {
        OffsetsCommitter committer = CreateCommitter();
        TaskCompletionSource callbackCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _callbackCompletion = callbackCompletion.Task;

        Store(committer, Partition0, 1);
        committer.Commit();
        await WaitUntilAsync(() => _notifications.Count == 1);
        Store(committer, Partition0, 2);
        committer.Commit();
        Task wait = committer.WaitForNotificationsAsync();

        await Should.ThrowAsync<TimeoutException>(() => wait.WaitAsync(TimeSpan.FromMilliseconds(100)));
        _notifications.Count.ShouldBe(1);

        callbackCompletion.SetResult();
        await wait.WaitAsync(Timeout);

        _notifications.Select(Describe).ShouldBe(["NoError: 0@1", "NoError: 0@2"]);
    }

    [Fact]
    public async Task Commit_ShouldNotifyInOrderOneAtATime_WhenCommitsAreConcurrentAndCallbacksThrow()
    {
        OffsetsCommitter committer = CreateCommitter();
        int runningCallbacks = 0;
        int maxRunningCallbacks = 0;
        long lastOffset = 0;
        _onNotify = _ =>
        {
            maxRunningCallbacks = Math.Max(maxRunningCallbacks, Interlocked.Increment(ref runningCallbacks));
            Thread.SpinWait(100);
            Interlocked.Decrement(ref runningCallbacks);
            throw new InvalidOperationException("test");
        };

        await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    lock (_assignmentLock)
                    {
                        committer.OnOffsetStoredCore(new TopicPartitionOffset(Partition0, ++lastOffset));
                    }

                    committer.Commit();
                }
            }))).WaitAsync(Timeout);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        long[] notifiedOffsets = [.. _notifications.Select(offsets => offsets.Offsets.ShouldHaveSingleItem().Offset.Value)];
        notifiedOffsets.ShouldBeInOrder();
        notifiedOffsets.Last().ShouldBe(4000);
        maxRunningCallbacks.ShouldBe(1);
    }

    [Fact]
    public async Task OnAutoCommitted_ShouldNotifyWithoutPartitionsThatWereNotCommitted()
    {
        OffsetsCommitter committer = CreateAutoCommitter();

        committer.OnAutoCommitted(CreateResult("0@5 1@-1001"));
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);
        committer.OnAutoCommitted(CreateResult("0@-1001 1@-1001"));
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _notifications.Select(Describe).ShouldBe(["NoError: 0@5"]);
    }

    [Fact]
    public async Task OnAutoCommitted_ShouldNotLeakExecutionContext()
    {
        OffsetsCommitter committer = CreateAutoCommitter();
        AsyncLocal<string> asyncLocal = new();
        ConcurrentQueue<string?> values = [];
        _onNotify = _ => values.Enqueue(asyncLocal.Value);

        asyncLocal.Value = "polling";
        committer.OnAutoCommitted(CreateResult("0@5"));
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        values.ShouldBe([null]);
    }

    [Theory]
    [InlineData("0@5;0@6 1@2;1@3", "NoError: 0@6 1@3")]
    [InlineData("0@5;0@-1001 1@2", "NoError: 0@5 1@2")]
    [InlineData("0@5!;0@6", "NoError: 0@6")]
    [InlineData("0@5!;1@2", "NoError: 0@5!RequestTimedOut 1@2")]
    [InlineData("0@5;0@6!", "NoError: 0@5 0@6!RequestTimedOut")]
    [InlineData("1@1;1@2!;0@5;1@3;0@6!", "NoError: 0@5 0@6!RequestTimedOut 1@3")]
    [InlineData("0@5!;0@6!", "RequestTimedOut: 0@6!RequestTimedOut")]
    public async Task OnAutoCommitted_ShouldMergeResults_WhenCallbackIsRunning(string results, string expectedNotification)
    {
        OffsetsCommitter committer = CreateAutoCommitter();
        using SemaphoreSlim callbackStarted = new(0);
        using SemaphoreSlim callbackReleased = new(0);
        _onNotify = _ =>
        {
            callbackStarted.Release();
            callbackReleased.Wait(Timeout).ShouldBeTrue();
        };
        committer.OnAutoCommitted(CreateResult("0@1"));
        (await callbackStarted.WaitAsync(Timeout)).ShouldBeTrue();

        results.Split(';').Select(CreateResult).ForEach(committer.OnAutoCommitted);
        callbackReleased.Release(2);
        await committer.WaitForNotificationsAsync().WaitAsync(Timeout);

        _notifications.Select(Describe).ShouldBe(["NoError: 0@1", expectedNotification]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);
        condition.Invoke().ShouldBeTrue();
    }

    private static string Describe(IEnumerable<TopicPartitionOffset> offsets) =>
        string.Join(' ', offsets.OrderBy(offset => offset.Partition.Value).Select(offset => $"{offset.Partition.Value}@{offset.Offset.Value}"));

    private static string Describe(CommittedOffsets offsets) =>
        $"{offsets.Error.Code}: " +
        string.Join(
            ' ',
            offsets.Offsets
                .OrderBy(offset => offset.Partition.Value)
                .Select(offset =>
                    $"{offset.Partition.Value}@{offset.Offset.Value}{(offset.Error.IsError ? $"!{offset.Error.Code}" : "")}"));

    // Like the client, which reports the error for the partitions too. An exclamation mark stands for a failure.
    private static CommittedOffsets CreateResult(string offsets)
    {
        TopicPartitionOffsetError[] results = [.. offsets.Split(' ').Select(ParseOffset)];

        static TopicPartitionOffsetError ParseOffset(string offset)
        {
            long[] values = [.. offset.TrimEnd('!').Split('@').Select(value => long.Parse(value, CultureInfo.InvariantCulture))];

            return new TopicPartitionOffsetError(
                new TopicPartitionOffset("topic", (int)values[0], values[1]),
                new Error(offset.EndsWith('!') ? ErrorCode.RequestTimedOut : ErrorCode.NoError));
        }

        return new CommittedOffsets(results, results[^1].Error);
    }

    private CommittedOffsets CommitToBroker(string description)
    {
        // Read first, since a test can replace it as soon as the commit is recorded
        Func<string, CommittedOffsets?> onCommit = _onCommit;
        _commits.Enqueue(description);

        return onCommit.Invoke(description) ?? new CommittedOffsets([], new Error(ErrorCode.NoError));
    }

    private void Store(OffsetsCommitter committer, TopicPartition partition, long offset)
    {
        lock (_assignmentLock)
        {
            committer.OnOffsetStoredCore(new TopicPartitionOffset(partition, offset));
        }
    }

    private void StoreAndRequest(OffsetsCommitter committer, TopicPartition partition, long offset)
    {
        lock (_assignmentLock)
        {
            committer.OnOffsetStoredCore(new TopicPartitionOffset(partition, offset));
            committer.RequestCommitCore();
        }
    }

    private OffsetsCommitter CreateAutoCommitter() => CreateCommitter(new KafkaConsumerConfiguration { EnableAutoCommit = true });

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Disposed with the test class")]
    private OffsetsCommitter CreateCommitter(KafkaConsumerConfiguration? configuration = null)
    {
        SilverbackLogger<KafkaConsumer> logger = new(new MappedLevelsLogger<KafkaConsumer>([], _loggerSubstitute));
        KafkaConsumer consumer = new(
            "test",
            _client,
            configuration ?? new KafkaConsumerConfiguration { EnableAutoCommit = false, CommitOffsetEach = 1 },
            Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>(),
            _callbacksInvoker,
            Substitute.For<IKafkaOffsetStoreFactory>(),
            ServiceProviderHelper.GetSubstitute(),
            logger);
        _consumers.Add(consumer);

        return new OffsetsCommitter(consumer, _callbacksInvoker, _assignmentLock, logger);
    }
}
