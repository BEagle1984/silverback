// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker;

public partial class MqttConsumerTests
{
    private static readonly TimeSpan AcknowledgmentTestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, "failed")]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, "communication error")]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, "connection lost")]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, "timeout")]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, "failed")]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, "communication error")]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, "connection lost")]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, "timeout")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the harness is disposed")]
    public async Task CommitAsync_ShouldReconnectOnceAndKeepConsuming_WhenAcknowledgmentFails(
        MqttQualityOfServiceLevel qualityOfServiceLevel,
        string failure)
    {
        await using AcknowledgmentConsumerHarness harness = new(
            qualityOfServiceLevel,
            failure == "timeout" ? TimeSpan.FromMilliseconds(100) : null);
        int attemptsCount = 0;
        harness.BeforeAcknowledge = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref attemptsCount) > 1)
                return;

            if (failure == "timeout")
                await Task.Delay(Timeout.Infinite, cancellationToken);

            if (failure == "connection lost")
                harness.IsNativeClientConnected = false;

            throw failure == "communication error"
                ? new MqttCommunicationException("Broken pipe")
                : new InvalidOperationException("Acknowledgment failed.");
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.Behavior.WaitUntilCommittedAsync(0);
        await harness.WaitForConnectionAsync(2);

        // Delivered again by the broker
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => harness.Acknowledged.Count == 2, AcknowledgmentTestTimeout);

        harness.Acknowledged.ShouldBe([0, 1]);
        attemptsCount.ShouldBe(3);
        harness.ConnectionsCount.ShouldBe(2);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        Type exceptionType = failure switch
        {
            "timeout" => typeof(TaskCanceledException),
            "communication error" => typeof(MqttCommunicationException),
            _ => typeof(InvalidOperationException)
        };
        harness.Logger.Received(
            LogLevel.Warning,
            exceptionType,
            $"Failed to acknowledge message {harness.Behavior.GetMessageIds(0)[0]} from topic topic | ConsumerName: acknowledgment-test",
            4012,
            expectedCount: 1);
        harness.Logger.DidNotReceive(LogLevel.Critical, null);
    }

    // Nothing is sent to the broker, hence nothing is delivered again
    [Fact]
    public async Task CommitAsync_ShouldNotReconnect_WhenHandlingOfQoS0MessageCannotBeNotified()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtMostOnce);
        harness.BeforeAcknowledge = (number, _) =>
            number == 0 ? throw new InvalidOperationException("Acknowledgment failed.") : Task.CompletedTask;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await AsyncTestingUtil.WaitAsync(() => !harness.Acknowledged.IsEmpty, AcknowledgmentTestTimeout);

        harness.Acknowledged.ShouldBe([1]);
        harness.ConnectionsCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CommitAsync_ShouldReconnectWithoutAcknowledgingFollowingChunks_WhenAcknowledgmentOfChunkFails(int failingChunk)
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        ConcurrentQueue<int> attempts = new();
        harness.BeforeAcknowledge = (number, _) =>
        {
            attempts.Enqueue(number);

            return number == failingChunk ? throw new InvalidOperationException("Acknowledgment failed.") : Task.CompletedTask;
        };
        harness.Behavior.ChunksCount = 3;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.DeliverAsync(2);
        await harness.Behavior.WaitUntilCommittedAsync(2);
        await harness.WaitForConnectionAsync(2);

        // The other chunks are left to be delivered again by the broker
        attempts.ShouldBe(Enumerable.Range(0, failingChunk + 1));
        harness.Acknowledged.ShouldBe(Enumerable.Range(0, failingChunk));
    }

    // The broker wouldn't deliver the message again on the same connection
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the harness is disposed")]
    public async Task CommitAsync_ShouldReconnect_WhenAcknowledgmentFailsAfterConsumerWasStopped(
        MqttQualityOfServiceLevel qualityOfServiceLevel,
        bool isRestarted)
    {
        await using AcknowledgmentConsumerHarness harness = new(qualityOfServiceLevel);
        TaskCompletionSource acknowledging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseAcknowledgment = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeAcknowledge = async (_, _) =>
        {
            if (!acknowledging.TrySetResult())
                return;

            await releaseAcknowledgment.Task.WaitAsync(AcknowledgmentTestTimeout, CancellationToken.None);
            throw new InvalidOperationException("Acknowledgment failed.");
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await acknowledging.Task.WaitAsync(AcknowledgmentTestTimeout);

        // The message is still being acknowledged when the user stops the consumer (and starts it again)
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(AcknowledgmentTestTimeout);

        if (isRestarted)
            await harness.Consumer.StartAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);

        releaseAcknowledgment.SetResult();
        await harness.WaitForConnectionAsync(2);
        await harness.DeliverAsync(0);

        if (!isRestarted)
        {
            await Task.Delay(50);
            harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
            harness.Acknowledged.ShouldBeEmpty();
            await harness.Consumer.StartAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);
        }

        await AsyncTestingUtil.WaitAsync(() => !harness.Acknowledged.IsEmpty, AcknowledgmentTestTimeout);
        harness.Acknowledged.ShouldBe([0]);
        harness.ConnectionsCount.ShouldBe(2);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    // What is resolved is acknowledged before the stop completes, for the user to disconnect afterward
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked before the harness is disposed")]
    public async Task StopAsync_ShouldWaitForAcknowledgments()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        TaskCompletionSource acknowledging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseAcknowledgment = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeAcknowledge = async (_, _) =>
        {
            acknowledging.TrySetResult();
            await releaseAcknowledgment.Task.WaitAsync(AcknowledgmentTestTimeout, CancellationToken.None);
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.WaitUntilCommittedAsync(1);
        await acknowledging.Task.WaitAsync(AcknowledgmentTestTimeout);

        Task stopping = harness.Consumer.StopAsync().AsTask();
        await Task.Delay(50);
        stopping.IsCompleted.ShouldBeFalse();

        releaseAcknowledgment.SetResult();
        await stopping.WaitAsync(AcknowledgmentTestTimeout);

        harness.Acknowledged.ShouldBe([0, 1]);
    }

    private sealed class AcknowledgmentConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttQualityOfServiceLevel _qualityOfServiceLevel;

        private readonly TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Func<MqttApplicationMessageReceivedEventArgs, Task>? _messageReceived;

        private int _connectionsCount;

        private int _subscriptionsCount;

        private int _lastPacketIdentifier;

        public AcknowledgmentConsumerHarness(MqttQualityOfServiceLevel qualityOfServiceLevel, TimeSpan? acknowledgmentTimeout = null)
        {
            _qualityOfServiceLevel = qualityOfServiceLevel;

            _nativeClient.IsConnected.Returns(_ => IsNativeClientConnected);

            _nativeClient.When(client => client.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
                .Do(call => _messageReceived = call.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

            Func<Task> raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                await raiseConnectingAsync();
                IsNativeClientConnected = true;
                Interlocked.Increment(ref _connectionsCount);

                return new MqttClientConnectResult();
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                IsNativeClientConnected = false;

                return Task.CompletedTask;
            });

            _nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(new MqttClientSubscribeResult(0, [], "", []));

            MqttClientConfigurationBuilder builder = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("acknowledgment-test-broker")
                .WithClientId("acknowledgment-test")
                .Consume(endpoint => endpoint.ConsumeFrom("topic"));

            if (acknowledgmentTimeout.HasValue)
                builder.WithAcknowledgmentTimeout(acknowledgmentTimeout.Value);

            MqttClientConfiguration configuration = builder.Build();
            Client = new MqttClientWrapper(
                "acknowledgment-test",
                _nativeClient,
                configuration,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider.System,
                Substitute.For<ISilverbackLogger>());

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([Behavior]);

            // Only the warnings and errors are recorded, which are written after the tests synchronized with them
            Consumer = new MqttConsumer(
                "acknowledgment-test",
                Client,
                configuration,
                behaviors,
                MqttServiceProviderHelper.GetSubstitute(),
                new SilverbackLogger<MqttConsumer>(new MappedLevelsLogger<MqttConsumer>([], Logger)));

            // Added after the consumer, which updates its status in its own handler
            Client.Subscribed.AddHandler(_ =>
            {
                Interlocked.Increment(ref _subscriptionsCount);
                _subscribed.TrySetResult(true);

                return ValueTask.CompletedTask;
            });
        }

        public MqttClientWrapper Client { get; }

        public MqttConsumer Consumer { get; }

        public LoggerSubstitute<MqttConsumer> Logger { get; } = new(LogLevel.Warning);

        public AcknowledgingBehavior Behavior { get; } = new();

        public ConcurrentQueue<int> Acknowledged { get; } = new();

        public Func<int, CancellationToken, Task>? BeforeAcknowledge { get; set; }

        public bool IsNativeClientConnected { get; set; }

        public int ConnectionsCount => _connectionsCount;

        public async Task ConnectAsync()
        {
            await Client.ConnectAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);
            await _subscribed.Task.WaitAsync(AcknowledgmentTestTimeout);
        }

        public async Task WaitForConnectionAsync(int count)
        {
            await AsyncTestingUtil.WaitAsync(() => _subscriptionsCount == count, AcknowledgmentTestTimeout);

            _subscriptionsCount.ShouldBe(count);
        }

        public Task DeliverAsync(byte number)
        {
            MqttApplicationMessageReceivedEventArgs eventArgs = new(
                "acknowledgment-test",
                new MqttApplicationMessage
                {
                    Topic = "topic",
                    Payload = new ReadOnlySequence<byte>([number]),
                    QualityOfServiceLevel = _qualityOfServiceLevel
                },
                new MqttPublishPacket
                {
                    QualityOfServiceLevel = _qualityOfServiceLevel,
                    PacketIdentifier = (ushort)Interlocked.Increment(ref _lastPacketIdentifier)
                },
                (_, cancellationToken) => AcknowledgeAsync(number, cancellationToken));

            return _messageReceived.ShouldNotBeNull().Invoke(eventArgs).WaitAsync(AcknowledgmentTestTimeout);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisconnectAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);
            Consumer.Dispose();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }

        private async Task AcknowledgeAsync(int number, CancellationToken cancellationToken)
        {
            if (BeforeAcknowledge != null)
                await BeforeAcknowledge(number, cancellationToken);

            Acknowledged.Enqueue(number);
        }
    }

    // Commits the messages like the pipeline does
    private sealed class AcknowledgingBehavior : IConsumerBehavior
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _commits = new();

        private readonly ConcurrentDictionary<int, ConcurrentQueue<string>> _messageIds = new();

        private readonly List<IBrokerMessageIdentifier> _identifiers = [];

        private DeliveryTransaction _transaction = new();

        public int SortIndex => 0;

        // Greater than 1 to buffer the messages up to that number and commit them together
        public int ChunksCount { get; set; } = 1;

        public Task WaitUntilCommittedAsync(int number) => GetCommit(number).Task.WaitAsync(AcknowledgmentTestTimeout);

        // One for each delivery
        public string[] GetMessageIds(int number) => [.. _messageIds[number]];

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage.ShouldNotBeNull().ReadByte();
                IBrokerMessageIdentifier identifier = context.Envelope.BrokerMessageIdentifier;
                _messageIds.GetOrAdd(number, _ => []).Enqueue(((MqttMessageIdentifier)identifier).MessageId);
                _identifiers.Add(identifier);
                context.Incarnation.Ledger.Join(identifier, _transaction);

                if (_identifiers.Count < ChunksCount)
                    return;

                IBrokerMessageIdentifier[] identifiers = [.. _identifiers];
                DeliveryTransaction transaction = _transaction;
                _identifiers.Clear();
                _transaction = new DeliveryTransaction();

                context.Incarnation.Ledger.Report(transaction, identifier, DeliveryOutcome.Committed).ShouldBeTrue();
                await context.Consumer.CommitAsync(identifiers);
                GetCommit(number).TrySetResult();
            }
        }

        private TaskCompletionSource GetCommit(int number) =>
            _commits.GetOrAdd(number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
