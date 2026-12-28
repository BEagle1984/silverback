// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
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
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker;

public partial class MqttConsumerTests
{
    private const string FatalErrorMessage =
        "Fatal error occurred processing consumed message; the client will be disconnected, unless the consumer was already stopped | ConsumerName: acknowledgment-test";

    private static readonly TimeSpan AcknowledgmentTestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    public async Task CommitAsync_ShouldLogAndKeepConsuming_WhenAcknowledgmentFailsWithQoSLowerThan2(
        MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        await using AcknowledgmentConsumerHarness harness = new(qualityOfServiceLevel);
        harness.BeforeAcknowledge = (number, _) =>
            number == 0 ? throw new InvalidOperationException("Acknowledgment failed.") : Task.CompletedTask;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.GetCommitResultAsync(1);

        commitFailure.ShouldBeNull();
        harness.Acknowledged.ShouldBe([1]);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            $"Failed to acknowledge message {harness.Behavior.GetMessageId(0)} from topic topic | ConsumerName: acknowledgment-test",
            4012,
            "Acknowledgment failed.");
    }

    [Fact]
    public async Task CommitAsync_ShouldLogAndKeepConsuming_WhenQoS2AcknowledgmentFailsWithCommunicationError()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.BeforeAcknowledge = (number, _) =>
            number == 0 ? throw new MqttCommunicationException("Broken pipe") : Task.CompletedTask;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);
        await harness.DeliverAsync(1);
        await harness.Behavior.GetCommitResultAsync(1);

        commitFailure.ShouldBeNull();
        harness.Acknowledged.ShouldBe([1]);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(MqttCommunicationException),
            $"Failed to acknowledge message {harness.Behavior.GetMessageId(0)} from topic topic | ConsumerName: acknowledgment-test",
            4012,
            "Broken pipe");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the commit, before the harness is disposed")]
    public async Task CommitAsync_ShouldLog_WhenQoS2AcknowledgmentFailsBecauseConnectionWasLost()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.BeforeAcknowledge = (_, _) =>
        {
            harness.IsNativeClientConnected = false;
            throw new InvalidOperationException("Connection lost.");
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);

        commitFailure.ShouldBeNull();
        harness.Acknowledged.ShouldBeEmpty();
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            $"Failed to acknowledge message {harness.Behavior.GetMessageId(0)} from topic topic | ConsumerName: acknowledgment-test",
            4012,
            "Connection lost.");
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the processing, before the harness is disposed")]
    public async Task CommitAsync_ShouldNotAcknowledge_WhenClientIsDisconnected(MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        await using AcknowledgmentConsumerHarness harness = new(qualityOfServiceLevel);
        int acknowledgmentAttempts = 0;
        harness.BeforeAcknowledge = (_, _) =>
        {
            Interlocked.Increment(ref acknowledgmentAttempts);

            return Task.CompletedTask;
        };

        // The connection is lost before committing, while the client didn't notice it yet
        harness.Behavior.BeforeCommit = _ => harness.IsNativeClientConnected = false;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);

        commitFailure.ShouldBeNull();
        acknowledgmentAttempts.ShouldBe(0);
        harness.Acknowledged.ShouldBeEmpty();

        // Only the acknowledgments that are sent are checked
        harness.Logger.DidNotReceive(LogLevel.Error, null, eventId: IntegrationLogEvents.DeliveryCheckFailed.EventId.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_ShouldNotLogFailedCheck_WhenMessageIsResolved(bool isSkipped)
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        DeliveryOutcome outcome = isSkipped ? DeliveryOutcome.Skipped : DeliveryOutcome.Committed;
        harness.Behavior.BeforeCommit = context =>
            context.Incarnation.Ledger.Leave(context.Envelope.BrokerMessageIdentifier, outcome);
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.Behavior.GetCommitResultAsync(0);

        harness.Acknowledged.ShouldBe([0]);
        harness.Logger.DidNotReceive(LogLevel.Error, null, eventId: IntegrationLogEvents.DeliveryCheckFailed.EventId.Id);
    }

    [Fact]
    public async Task CommitAsync_ShouldAcknowledgeAndLogFailedCheck_WhenMessageIsNotResolved()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.Behavior.GetCommitResultAsync(0);

        harness.Acknowledged.ShouldBe([0]);
        ShouldReceiveSingleFailedCheck(harness, "without being resolved.");
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the processing, before the harness is disposed")]
    public async Task CommitAsync_ShouldAcknowledgeAndLogFailedCheck_WhenMessageWasAcknowledgedAlready()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.Behavior.BeforeCommit = context =>
        {
            MqttMessageIdentifier identifier = (MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier;
            context.Incarnation.Ledger.Leave(identifier, DeliveryOutcome.Committed);
            GetInProcessingMessages(harness.Consumer)[identifier.MessageId].TryRecordAcknowledgment().ShouldBeTrue();
        };
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.Behavior.GetCommitResultAsync(0);

        harness.Acknowledged.ShouldBe([0]);
        ShouldReceiveSingleFailedCheck(harness, "more than once.");
    }

    [Fact]
    public async Task CommitAsync_ShouldLogTimeout_WhenAcknowledgmentWithQoSLowerThan2TimesOut()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce, TimeSpan.FromMilliseconds(100));
        TaskCompletionSource<bool> acknowledgmentCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeAcknowledge = CreateHangingAcknowledgment(acknowledgmentCanceled);
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);

        commitFailure.ShouldBeNull();
        acknowledgmentCanceled.Task.IsCompleted.ShouldBeTrue();
        harness.Acknowledged.ShouldBeEmpty();
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(TaskCanceledException),
            $"Failed to acknowledge message {harness.Behavior.GetMessageId(0)} from topic topic | ConsumerName: acknowledgment-test",
            4012);
    }

    [Fact]
    public async Task CommitAsync_ShouldStopReaderAndDisconnect_WhenQoS2AcknowledgmentTimesOut()
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce, TimeSpan.FromMilliseconds(100));
        TaskCompletionSource<bool> acknowledgmentCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeAcknowledge = CreateHangingAcknowledgment(acknowledgmentCanceled);
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, AcknowledgmentTestTimeout);

        commitFailure.ShouldBeOfType<TaskCanceledException>();
        acknowledgmentCanceled.Task.IsCompleted.ShouldBeTrue();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        // The reader rethrows the acknowledgment failure instead of exiting as canceled, which wouldn't disconnect
        harness.Logger.Received(LogLevel.Critical, typeof(MqttAcknowledgeException), FatalErrorMessage, 1004, "The message couldn't be acknowledged.");
        harness.Logger.DidNotReceive(LogLevel.Warning, typeof(TaskCanceledException), null, 4012);
    }

    [Theory]
    [InlineData(true, typeof(MqttAcknowledgeException))]
    [InlineData(false, typeof(InvalidOperationException))]
    public async Task CommitAsync_ShouldStopReaderAndDisconnect_WhenQoS2AcknowledgmentFailsWhileConnected(
        bool isFailureHandled,
        Type expectedFatalExceptionType)
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.BeforeAcknowledge = (_, _) => throw new InvalidOperationException("Acknowledgment failed.");
        harness.Behavior.IsCommitFailureHandled = isFailureHandled;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, AcknowledgmentTestTimeout);

        commitFailure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Acknowledgment failed.");
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Acknowledged.ShouldBeEmpty();

        // When the failure is handled (e.g. by an error policy), the reader still observes it, wrapped, through the message
        harness.Logger.Received(LogLevel.Critical, expectedFatalExceptionType, FatalErrorMessage, 1004);
        harness.Logger.DidNotReceive(LogLevel.Warning, typeof(InvalidOperationException), null, 4012);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CommitAsync_ShouldDisconnectWithoutAcknowledgingFollowingChunks_WhenQoS2AcknowledgmentOfChunkFails(int failingChunk)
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
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(2);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, AcknowledgmentTestTimeout);

        // The other chunks are left to be delivered again by the broker
        commitFailure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Acknowledgment failed.");
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        attempts.ShouldBe(Enumerable.Range(0, failingChunk + 1));
        harness.Acknowledged.ShouldBe(Enumerable.Range(0, failingChunk));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the commit, before the harness is disposed")]
    public async Task CommitAsync_ShouldNotDisconnect_WhenQoS2AcknowledgmentFailsAfterConsumerWasStopped(bool isRestarted)
    {
        await using AcknowledgmentConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        TaskCompletionSource<bool> acknowledging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseAcknowledgment = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeAcknowledge = async (number, _) =>
        {
            if (number != 0)
                return;

            acknowledging.TrySetResult(true);
            await releaseAcknowledgment.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            throw new InvalidOperationException("Acknowledgment failed.");
        };
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await acknowledging.Task.WaitAsync(AcknowledgmentTestTimeout);

        // The message is still being acknowledged when the user stops the consumer (and starts it again)
        await harness.Consumer.StopAsync(false).AsTask().WaitAsync(AcknowledgmentTestTimeout);

        if (isRestarted)
            await harness.Consumer.StartAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);

        releaseAcknowledgment.TrySetResult(true);
        Exception? commitFailure = await harness.Behavior.GetCommitResultAsync(0);
        commitFailure.ShouldBeOfType<InvalidOperationException>();

        if (isRestarted)
        {
            await harness.DeliverAsync(1);
            await harness.Behavior.GetCommitResultAsync(1);
            harness.Acknowledged.ShouldBe([1]);
        }

        // The client would be disconnected right after the failure
        await Task.Delay(100);

        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    private static void ShouldReceiveSingleFailedCheck(AcknowledgmentConsumerHarness harness, string failure)
    {
        int eventId = IntegrationLogEvents.DeliveryCheckFailed.EventId.Id;
        string message =
            $"Internal check failed: The message {harness.Behavior.GetMessageId(0)} is being acknowledged by " +
            $"{harness.Consumer.DisplayName} {failure}";

        harness.Logger.Received(LogLevel.Error, null, message, eventId);
        harness.Logger.Received(LogLevel.Error, null, eventId: eventId, expectedCount: 1);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_inProcessingMessages")]
    private static extern ref ConcurrentDictionary<string, ConsumedApplicationMessage> GetInProcessingMessages(MqttConsumer consumer);

    private static Func<int, CancellationToken, Task> CreateHangingAcknowledgment(TaskCompletionSource<bool> canceled) =>
        async (_, cancellationToken) =>
        {
            await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult(true));
            await Task.Delay(AcknowledgmentTestTimeout * 3, cancellationToken);
        };

    private sealed class AcknowledgmentConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttQualityOfServiceLevel _qualityOfServiceLevel;

        private readonly TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Func<MqttApplicationMessageReceivedEventArgs, Task>? _messageReceived;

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

        public async Task ConnectAsync()
        {
            await Client.ConnectAsync().AsTask().WaitAsync(AcknowledgmentTestTimeout);
            await _subscribed.Task.WaitAsync(AcknowledgmentTestTimeout);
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
                new MqttPublishPacket { QualityOfServiceLevel = _qualityOfServiceLevel },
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

    private sealed class AcknowledgingBehavior : IConsumerBehavior
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<Exception?>> _commitResults = new();

        private readonly ConcurrentDictionary<int, string> _messageIds = new();

        private readonly List<IBrokerMessageIdentifier> _identifiers = [];

        public int SortIndex => 0;

        // Greater than 1 to buffer the messages up to that number and commit them together
        public int ChunksCount { get; set; } = 1;

        public Action<ConsumerPipelineContext>? BeforeCommit { get; set; }

        // Swallows the commit failure, like an error policy handling it
        public bool IsCommitFailureHandled { get; set; }

        public Task<Exception?> GetCommitResultAsync(int number) =>
            GetCommitResult(number).Task.WaitAsync(AcknowledgmentTestTimeout);

        public string GetMessageId(int number) => _messageIds[number];

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage.ShouldNotBeNull().ReadByte();
                _messageIds[number] = ((MqttMessageIdentifier)context.Envelope.BrokerMessageIdentifier).MessageId;

                _identifiers.Add(context.Envelope.BrokerMessageIdentifier);

                if (_identifiers.Count < ChunksCount)
                {
                    context.BufferedChunk = new BufferedChunk();
                    return;
                }

                IBrokerMessageIdentifier[] identifiers = [.. _identifiers];
                _identifiers.Clear();

                if (identifiers.Length > 1)
                    ((IChunkAssemblingConsumer)context.Consumer).GroupChunks(identifiers);

                BeforeCommit?.Invoke(context);

                try
                {
                    await context.Consumer.CommitAsync(identifiers);
                }
                catch (Exception ex)
                {
                    GetCommitResult(number).TrySetResult(ex);

                    if (IsCommitFailureHandled)
                        return;

                    throw;
                }

                GetCommitResult(number).TrySetResult(null);
            }
        }

        private TaskCompletionSource<Exception?> GetCommitResult(int number) =>
            _commitResults.GetOrAdd(number, _ => new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
