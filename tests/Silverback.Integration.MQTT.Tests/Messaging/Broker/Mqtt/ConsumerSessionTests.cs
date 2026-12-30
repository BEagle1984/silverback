// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Mqtt;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public sealed class ConsumerSessionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly System.Threading.Lock _stateLock = new();

    private readonly ConsumerChannel _channel = new(10, 0, Substitute.For<ISilverbackLogger>());

    private readonly ConcurrentQueue<int> _acknowledged = [];

    private readonly ConcurrentQueue<(ConsumerSession Session, ConsumedApplicationMessage Message, Exception Exception, bool IsLockHeld)>
        _failures = [];

    private readonly ConsumerSession _session;

    // Called with the number of the message, before it's recorded as acknowledged
    private Func<int, CancellationToken, Task> _acknowledgeAsync = (_, _) => Task.CompletedTask;

    public ConsumerSessionTests()
    {
        _session = CreateSession(Timeout);
    }

    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldAcknowledgeInReceiveOrder_WhenResolvedInAnotherOrder()
    {
        ConsumedApplicationMessage[] messages = Add(1, 2, 3, 4);

        Resolve(messages[2]);
        Resolve(messages[1]);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBeEmpty();

        Resolve(messages[0]);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([1, 2, 3]);

        Resolve(messages[3]);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldAcknowledgeOneMessageAtATime_WhenOthersAreResolvedMeanwhile()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int startedCount = 0;
        _acknowledgeAsync = async (_, _) =>
        {
            Interlocked.Increment(ref startedCount);
            sending.TrySetResult();
            await release.Task;
        };
        ConsumedApplicationMessage[] messages = Add(1, 2, 3);

        Resolve(messages[0]);
        Task firstSending = _session.Sending;
        await sending.Task.WaitAsync(Timeout);
        Resolve(messages[1]);
        Resolve(messages[2]);

        // The one that is running sends the others as well
        _session.Sending.ShouldBeSameAs(firstSending);
        startedCount.ShouldBe(1);

        release.SetResult();
        await firstSending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([1, 2, 3]);
    }

    // The caller holds the lock and must not wait for the broker. Its context belongs to the message being committed.
    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldAcknowledgeWithoutLockAndExecutionContext()
    {
        AsyncLocal<string?> asyncLocal = new() { Value = "caller" };
        bool? isLockFree = null;
        string? value = "not called";
        _acknowledgeAsync = (_, _) =>
        {
            isLockFree = _stateLock.TryEnter(Timeout);
            value = asyncLocal.Value;

            if (isLockFree == true)
                _stateLock.Exit();

            return Task.CompletedTask;
        };
        ConsumedApplicationMessage[] messages = Add(1);

        Resolve(messages[0]);
        await _session.Sending.WaitAsync(Timeout);

        isLockFree.ShouldBe(true);
        value.ShouldBeNull();
        asyncLocal.Value.ShouldBe("caller");
    }

    // The broker can reuse it as soon as it receives the acknowledgment
    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldReleasePacketIdentifierBeforeAcknowledging()
    {
        bool? isResent = null;
        _acknowledgeAsync = (_, _) =>
        {
            isResent = IsResent(1, CreateApplicationMessage(isDuplicate: true));
            return Task.CompletedTask;
        };
        ConsumedApplicationMessage[] messages = Add(1);
        IsResent(1, CreateApplicationMessage(isDuplicate: true)).ShouldBeTrue();

        Resolve(messages[0]);
        await _session.Sending.WaitAsync(Timeout);

        isResent.ShouldBe(false);
    }

    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldAcknowledgeEachMessageOnceInOrder_WhenResolvedConcurrently()
    {
        const int messagesCount = 2_000;
        ConsumedApplicationMessage[] messages = Add([.. Enumerable.Range(1, messagesCount)]);

        await Task.WhenAll(
            Enumerable.Range(0, 4).Select(taskIndex => Task.Run(() =>
            {
                for (int i = taskIndex; i < messagesCount; i += 4)
                {
                    Resolve(messages[i]);
                }
            }))).WaitAsync(Timeout);
        await _session.Sending.WaitAsync(Timeout);

        _acknowledged.ShouldBe(Enumerable.Range(1, messagesCount));
    }

    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldSendNothingPastFailedAcknowledgment()
    {
        InvalidOperationException exception = new("test");
        TaskCompletionSource failing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _acknowledgeAsync = async (number, _) =>
        {
            if (number != 2)
                return;

            failing.SetResult();
            await release.Task;
            throw exception;
        };
        ConsumedApplicationMessage[] messages = Add(1, 2, 3, 4);

        Resolve(messages[0]);
        Resolve(messages[1]);
        await failing.Task.WaitAsync(Timeout);
        Resolve(messages[2]);
        release.SetResult();
        await _session.Sending.WaitAsync(Timeout);

        // The function that ends the session might not have done it yet
        Resolve(messages[3]);
        await _session.Sending.WaitAsync(Timeout);

        _acknowledged.ShouldBe([1]);
        _failures.ShouldHaveSingleItem().ShouldBe((_session, messages[1], exception, false));
    }

    [Fact]
    public async Task AcknowledgeResolvedCore_ShouldFail_WhenAcknowledgmentTimesOut()
    {
        ConsumerSession session = CreateSession(TimeSpan.FromMilliseconds(50));
        _acknowledgeAsync = (_, cancellationToken) => Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
        ConsumedApplicationMessage message = CreateMessage(1);
        Add(session, message);

        Resolve(session, message);
        await session.Sending.WaitAsync(Timeout);

        _failures.ShouldHaveSingleItem().Exception.ShouldBeAssignableTo<OperationCanceledException>();
        _acknowledged.ShouldBeEmpty();
    }

    [Fact]
    public async Task EndCore_ShouldPreventNextAcknowledgments_WhenOneIsBeingSent()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _acknowledgeAsync = async (_, _) =>
        {
            sending.TrySetResult();
            await release.Task;
        };
        ConsumedApplicationMessage[] messages = Add(1, 2, 3);
        Resolve(messages[0]);
        Resolve(messages[1]);
        await sending.Task.WaitAsync(Timeout);

        End();
        release.SetResult();
        await _session.Sending.WaitAsync(Timeout);
        Resolve(messages[2]);
        await _session.Sending.WaitAsync(Timeout);

        _acknowledged.ShouldBe([1]);
        IsResent(2, CreateApplicationMessage(isDuplicate: true)).ShouldBeFalse();
    }

    [Fact]
    public void EndCore_ShouldSetState()
    {
        using CancellationTokenSource processingTokenSource = new();
        Task processing = new TaskCompletionSource().Task;
        _session.IsEnded.ShouldBeFalse();
        _session.Processing.IsCompleted.ShouldBeTrue();

        lock (_stateLock)
        {
            _session.EndCore(processing, processingTokenSource.Token);
        }

        _session.IsEnded.ShouldBeTrue();
        _session.Processing.ShouldBeSameAs(processing);
        _session.ProcessingToken.ShouldBe(processingTokenSource.Token);
    }

    // The broker doesn't expect the acknowledgment of the older message anymore: it would acknowledge the newer one
    [Fact]
    public async Task AddCore_ShouldReplaceOlderMessage_WhenPacketIdentifierIsReused()
    {
        ConsumedApplicationMessage olderMessage = CreateMessage(1, packetIdentifier: 5);
        ConsumedApplicationMessage nextMessage = CreateMessage(2, packetIdentifier: 6);
        ConsumedApplicationMessage newerMessage = CreateMessage(3, packetIdentifier: 5);
        Add(_session, olderMessage);
        Add(_session, nextMessage);
        Resolve(nextMessage);

        Add(_session, newerMessage);

        // It was held back only by the older one
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([2]);

        Resolve(olderMessage);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([2]);

        Resolve(newerMessage);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([2, 3]);
    }

    [Theory]
    [InlineData(1, true, "some-topic", "some-payload", true)]
    [InlineData(1, false, "some-topic", "some-payload", false)]
    [InlineData(2, true, "some-topic", "some-payload", false)]
    [InlineData(2, false, "some-topic", "some-payload", false)]
    [InlineData(1, true, "other-topic", "some-payload", false)]
    [InlineData(1, true, "some-topic", "same-length!", false)]
    [InlineData(1, true, "some-topic", "some", false)]
    public void IsResentCore_ShouldReturnTrueOnlyForUnacknowledgedMessageWithDupFlagAndSameContent(
        int packetIdentifier,
        bool isDuplicate,
        string topic,
        string payload,
        bool expected)
    {
        Add(1);

        IsResent((ushort)packetIdentifier, CreateApplicationMessage(topic, payload, isDuplicate: isDuplicate)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, MqttQualityOfServiceLevel.ExactlyOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, MqttQualityOfServiceLevel.AtLeastOnce)]
    public async Task AcknowledgeResolvedCore_ShouldAcknowledgeInReceiveOrder_WhenQualityOfServiceLevelsDiffer(
        MqttQualityOfServiceLevel firstLevel,
        MqttQualityOfServiceLevel secondLevel)
    {
        ConsumedApplicationMessage message1 = CreateMessage(1, qualityOfServiceLevel: firstLevel);
        ConsumedApplicationMessage message2 = CreateMessage(2, qualityOfServiceLevel: secondLevel);
        Add(_session, message1);
        Add(_session, message2);

        Resolve(message2);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBeEmpty();

        Resolve(message1);
        await _session.Sending.WaitAsync(Timeout);
        _acknowledged.ShouldBe([1, 2]);
    }

    public void Dispose() => _channel.Dispose();

    private static MqttApplicationMessage CreateApplicationMessage(
        string topic = "some-topic",
        string payload = "some-payload",
        MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
        bool isDuplicate = false) =>
        new()
        {
            Topic = topic,
            Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)),
            QualityOfServiceLevel = qualityOfServiceLevel,
            Dup = isDuplicate
        };

    private ConsumerSession CreateSession(TimeSpan acknowledgmentTimeout) => new(
        1,
        _stateLock,
        acknowledgmentTimeout,
        (session, message, exception) => _failures.Enqueue((session, message, exception, _stateLock.IsHeldByCurrentThread)));

    private ConsumedApplicationMessage CreateMessage(
        int number,
        int? packetIdentifier = null,
        MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce) => new(
        new MqttApplicationMessageReceivedEventArgs(
            "client1",
            CreateApplicationMessage(qualityOfServiceLevel: qualityOfServiceLevel),
            new MqttPublishPacket { PacketIdentifier = (ushort)(packetIdentifier ?? number) },
            async (_, cancellationToken) =>
            {
                await _acknowledgeAsync.Invoke(number, cancellationToken);
                _acknowledged.Enqueue(number);
            }),
        _channel,
        number);

    private ConsumedApplicationMessage[] Add(params IReadOnlyCollection<int> numbers)
    {
        ConsumedApplicationMessage[] messages = [.. numbers.Select(number => CreateMessage(number))];

        foreach (ConsumedApplicationMessage message in messages)
        {
            Add(_session, message);
        }

        return messages;
    }

    private void Add(ConsumerSession session, ConsumedApplicationMessage message)
    {
        lock (_stateLock)
        {
            session.AddCore(message);
        }
    }

    private void Resolve(ConsumedApplicationMessage message) => Resolve(_session, message);

    private void Resolve(ConsumerSession session, ConsumedApplicationMessage message)
    {
        lock (_stateLock)
        {
            message.IsResolved = true;
            session.AcknowledgeResolvedCore();
        }
    }

    private void End()
    {
        lock (_stateLock)
        {
            _session.EndCore(Task.CompletedTask, CancellationToken.None);
        }
    }

    private bool IsResent(ushort packetIdentifier, MqttApplicationMessage message)
    {
        lock (_stateLock)
        {
            return _session.IsResentCore(packetIdentifier, message);
        }
    }
}
