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
using MQTTnet.Formatter;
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
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types.Domain;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker;

public partial class MqttConsumerTests
{
    private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan BackpressureTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, true)]
    public async Task ReconnectAsync_ShouldConsumeNewMessages_WhenOldConnectionHasBufferedDeliveries(
        MqttQualityOfServiceLevel qualityOfServiceLevel,
        bool receiveBeforeConnected)
    {
        await using ReconnectConsumerHarness harness = new(qualityOfServiceLevel);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();

        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await disconnecting.WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0]);
        harness.Acknowledged.Select(acknowledgement => acknowledgement.Message).ShouldBe([0]);

        if (receiveBeforeConnected)
            harness.ReceiveBeforeConnected(2);

        await harness.ConnectAsync();

        if (!receiveBeforeConnected)
            await harness.DeliverAsync(2);

        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldAllBe(acknowledgement => acknowledgement.ReceivedConnection == acknowledgement.AcknowledgedConnection);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(2, 2, 2)
        ]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldReleaseBlockedDelivery_BeforeDisconnectingNativeClient()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task delivering = harness.DeliverAsync(2);
        delivering.IsCompleted.ShouldBeFalse();
        harness.PendingReceive = delivering;

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();

        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await disconnecting.WaitAsync(ReconnectTimeout);
        await delivering;
        harness.Received.Last().ProcessingFailed.ShouldBeTrue();
        harness.Received.Last().AutoAcknowledge.ShouldBeFalse();

        harness.Behavior.Processed.ShouldBe([0]);
        harness.Acknowledged.Select(acknowledgement => acknowledgement.Message).ShouldBe([0]);

        await harness.ConnectAsync();
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldAllBe(acknowledgement => acknowledgement.ReceivedConnection == acknowledgement.AcknowledgedConnection);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(2, 2, 2)
        ]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Consume_ShouldUseEveryChannel(int degreeOfParallelism)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce, degreeOfParallelism);
        TaskCompletionSource<bool> allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        harness.Behavior.ExpectedMessages = degreeOfParallelism;
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        harness.Behavior.BeforeProcessing = async () =>
        {
            if (Interlocked.Increment(ref started) == degreeOfParallelism)
                allStarted.TrySetResult(true);

            await release.Task.WaitAsync(ReconnectTimeout);
        };

        try
        {
            await harness.ConnectAsync();

            for (byte number = 0; number < degreeOfParallelism; number++)
            {
                await harness.DeliverAsync(number);
            }

            await allStarted.Task.WaitAsync(ReconnectTimeout);
            harness.Behavior.Processed.ShouldBeEmpty();
            release.TrySetResult(true);
            await harness.Behavior.AllProcessed.Task.WaitAsync(ReconnectTimeout);
            await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

            harness.Behavior.Processed.Order().ShouldBe(Enumerable.Range(0, degreeOfParallelism));
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldPreserveBufferedDeliveries_WhenConnectionWasNotClosed()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task stopping = harness.Consumer.StopAsync().AsTask();

        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await stopping.WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0]);

        await harness.Consumer.StartAsync();
        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 1, 2]);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(1, 1, 1),
            new Acknowledgement(2, 1, 1)
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_ShouldReportGrantedTopicFiltersOnly_WhenBrokerRejectsSubscriptions(bool rejectAll)
    {
        bool isConnected = false;
        IMqttClient nativeClient = Substitute.For<IMqttClient>();
        nativeClient.IsConnected.Returns(_ => isConnected);
        nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            isConnected = true;
            return new MqttClientConnectResult();
        });
        nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            isConnected = false;
            return Task.CompletedTask;
        });
        nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            Task.FromResult(
                new MqttClientSubscribeResult(
                    0,
                    [
                        .. call.Arg<MqttClientSubscribeOptions>().TopicFilters.Select((filter, index) =>
                            new MqttClientSubscribeResultItem(
                                filter,
                                rejectAll || index > 0 ? MqttClientSubscribeResultCode.NotAuthorized : MqttClientSubscribeResultCode.GrantedQoS0))
                    ],
                    "",
                    [])));

        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .WithClientId("test-client")
            .Consume(endpoint => endpoint.ConsumeFrom("topic1", "topic2"))
            .Build();
        await using MqttClientWrapper client = new(
            "client1",
            nativeClient,
            configuration,
            callbacksInvoker,
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([]);
        LoggerSubstitute<MqttConsumer> loggerSubstitute = new(LogLevel.Trace);
        using MqttConsumer consumer = new(
            "consumer1",
            client,
            configuration,
            behaviors,
            MqttServiceProviderHelper.GetSubstitute(),
            new SilverbackLogger<MqttConsumer>(new MappedLevelsLogger<MqttConsumer>([], loggerSubstitute)));

        await client.ConnectAsync();

        // The connected callbacks are invoked after the Subscribed event
        using CancellationTokenSource timeout = new(ReconnectTimeout);

        while (!callbacksInvoker.ReceivedCalls().Any(call =>
                   call.GetMethodInfo().IsGenericMethod &&
                   call.GetMethodInfo().GetGenericArguments()[0] == typeof(IMqttClientConnectedCallback)))
        {
            await Task.Delay(10, timeout.Token);
        }

        consumer.StatusInfo.Status.ShouldBe(rejectAll ? ConsumerStatus.Started : ConsumerStatus.Connected);
        loggerSubstitute.DidNotReceive(LogLevel.Information, null, "Consumer subscribed to topic2 | ClientName: client1, ClientId: test-client, ConsumerName: consumer1", 4041);

        if (rejectAll)
            loggerSubstitute.DidNotReceive(LogLevel.Information, null, "Consumer subscribed to topic1 | ClientName: client1, ClientId: test-client, ConsumerName: consumer1", 4041);
        else
            loggerSubstitute.Received(LogLevel.Information, null, "Consumer subscribed to topic1 | ClientName: client1, ClientId: test-client, ConsumerName: consumer1", 4041);

        await client.DisconnectAsync();
    }

    [Fact]
    public async Task StartAsync_ShouldRestoreConnectedStatus_WhenConnectionWasNotClosed()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);

        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await harness.Consumer.StartAsync();

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        harness.Consumer.StatusInfo.History
            .TakeLast(2)
            .Select(change => change.Status)
            .ShouldBe([ConsumerStatus.Stopped, ConsumerStatus.Connected]);

        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task StartAsync_ShouldRestoreConnectedStatus_BeforeConsumingBufferedDeliveries()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task stopping = harness.Consumer.StopAsync().AsTask();

        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await stopping.WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        // Give the reader the chance to take the buffered delivery while the consumer is still starting: if the status is
        // restored after the reading was started, the delivery is consumed while the status is still Stopped
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Behavior.BeforeProcessing = () =>
        {
            processingStarted.TrySetResult(true);

            return Task.CompletedTask;
        };
        harness.BeforeIsConnectedRead = () => processingStarted.Task.Wait(TimeSpan.FromMilliseconds(250));

        try
        {
            await harness.Consumer.StartAsync();
        }
        finally
        {
            harness.BeforeIsConnectedRead = null;
        }

        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Fact]
    public async Task StartAsync_ShouldNotReportConnected_WhenClientIsNotConnectedYet()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        TaskCompletionSource<bool> connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Client.Subscribed.AddHandler(_ =>
        {
            subscribed.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        // Hold the native connection back: the client is initialized but not connected
        harness.PendingReceive = connecting.Task;

        try
        {
            await harness.Client.ConnectAsync().AsTask().WaitAsync(ReconnectTimeout);
            await harness.Consumer.StartAsync();

            harness.Client.IsConnected.ShouldBeFalse();
            harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

            connecting.TrySetResult(true);
            await subscribed.Task.WaitAsync(ReconnectTimeout);

            harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        }
        finally
        {
            connecting.TrySetResult(true);
        }
    }

    [Fact]
    public async Task StartAsync_ShouldNotReportConnected_WhenConnectedEventIsNotRaisedYet()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        TaskCompletionSource<bool> initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MqttConsumer consumer = harness.Consumer;
        ConsumerStatus? statusAfterStart = null;

        harness.Client.Subscribed.AddHandler(_ =>
        {
            subscribed.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        // The native client is already connected, but the Connected event is not raised until the connection is completed
        harness.BeforeConnected = async () =>
        {
            await initialized.Task.WaitAsync(ReconnectTimeout);
            await consumer.StartAsync();

            statusAfterStart = consumer.StatusInfo.Status;
        };

        try
        {
            await harness.Client.ConnectAsync().AsTask().WaitAsync(ReconnectTimeout);
            initialized.TrySetResult(true);
            await subscribed.Task.WaitAsync(ReconnectTimeout);

            statusAfterStart.ShouldBe(ConsumerStatus.Started);
            consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
            consumer.StatusInfo.History
                .Select(change => change.Status)
                .ShouldBe([ConsumerStatus.Started, ConsumerStatus.Connected]);
        }
        finally
        {
            harness.BeforeConnected = null;
            initialized.TrySetResult(true);
        }
    }

    [Fact]
    public async Task ConnectAsync_ShouldReportConnected_WhenTopicsAreSubscribed()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        TaskCompletionSource<bool> subscribing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseSubscribe = new(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.BeforeSubscribe = async () =>
        {
            subscribing.TrySetResult(true);
            await releaseSubscribe.Task.WaitAsync(ReconnectTimeout);
        };

        Task connecting = harness.ConnectAsync();

        await subscribing.Task.WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        releaseSubscribe.TrySetResult(true);
        await connecting;

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
        harness.Consumer.StatusInfo.History
            .Select(change => change.Status)
            .ShouldBe([ConsumerStatus.Started, ConsumerStatus.Connected]);
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotReportConnected_WhenStoppedBeforeTopicsAreSubscribed()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        TaskCompletionSource<bool> subscribing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseSubscribe = new(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.BeforeSubscribe = async () =>
        {
            subscribing.TrySetResult(true);
            await releaseSubscribe.Task.WaitAsync(ReconnectTimeout);
        };

        Task connecting = harness.ConnectAsync();

        await subscribing.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        releaseSubscribe.TrySetResult(true);
        await connecting;

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await harness.Consumer.StartAsync();

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Connected);
    }

    [Fact]
    public async Task StartAsync_ShouldRetryRolledBackDelivery_WhenStoppedBeforeRetrying()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.Behavior.RollbackFirstAttempt = true;
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task stopping = harness.Consumer.StopAsync().AsTask();

        // The reading is stopped before the processing is canceled, so the delivery is rolled back after the reader stopped
        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await stopping.WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBeEmpty();
        harness.Acknowledged.ShouldBeEmpty();

        await harness.Consumer.StartAsync();
        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 1]);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(1, 1, 1)
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The start is awaited before the harness is disposed")]
    public async Task StartAsync_ShouldStopReadingAndCancelSubscribers_WhenStartFails(bool isStopRequested)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.Behavior.RollbackCanceledProcessing = true;
        harness.Behavior.ExpectedMessages = 2;
        await harness.ConnectAsync();
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(0);
        harness.Consumer.OnReadingStarted = async () =>
        {
            harness.Consumer.OnReadingStarted = null;
            await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);

            if (isStopRequested)
                harness.Behavior.RequestStop();

            throw new InvalidOperationException("Start failed");
        };

        InvalidOperationException exception = await Should.ThrowAsync<InvalidOperationException>(
            harness.Consumer.StartAsync().AsTask().WaitAsync(ReconnectTimeout));

        exception.Message.ShouldBe("Start failed");
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        // The subscriber can wait for its token
        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);

        if (isStopRequested)
        {
            // The request accepted before the failure is still carried out, and isn't left pending
            await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, ReconnectTimeout);
            harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

            await harness.ConnectAsync();
            await harness.DeliverAsync(0);
        }
        else
        {
            await harness.Consumer.StartAsync().AsTask().WaitAsync(ReconnectTimeout);
        }

        await harness.DeliverAsync(1);
        await harness.Behavior.AllProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        // The canceled processing isn't retried until the next start
        harness.Behavior.CanceledAttempts.ShouldBe(1);
        harness.Behavior.Processed.ShouldBe([0, 1]);
    }

    [Fact]
    public async Task StopAsync_ShouldNotWaitForStopRequestedByProcessing_WhenWaitingForThatProcessing()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.Behavior.RollbackFirstAttempt = true;
        harness.Behavior.StopBeforeRollback = true;
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task stopping = harness.Consumer.StopAsync().AsTask();

        // The canceled processing stops the consumer and rolls back, as the error policies do, while the stop waits for it
        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await stopping.WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBeEmpty();
        harness.Acknowledged.ShouldBeEmpty();

        await harness.Consumer.StartAsync();
        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 1]);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(1, 1, 1)
        ]);

        // The request of the processing already canceled by the user was ignored
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task StopAsync_ShouldSkipDeferredRestart_WhenStoppedAgainWhileReaderIsStillProcessing()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.Behavior.RollbackCanceledProcessing = true;
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        // The restart is deferred until the reader stops handling the delivery, which ignores the cancellation
        await harness.Consumer.StopAsync(false);
        await harness.Consumer.StartAsync();

        Task stopping = harness.Consumer.StopAsync().AsTask();
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await stopping.WaitAsync(ReconnectTimeout);

        // A reader resumed by the deferred restart would retry the delivery with the canceled processing in a loop
        await Task.WhenAny(harness.Behavior.CanceledProcessingRetried.Task, Task.Delay(TimeSpan.FromMilliseconds(250)));

        harness.Behavior.CanceledAttempts.ShouldBe(1);
        harness.Behavior.Processed.ShouldBeEmpty();
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await harness.Consumer.StartAsync();
        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.CanceledAttempts.ShouldBe(1);
        harness.Behavior.Processed.ShouldBe([0, 1]);
        harness.Acknowledged.ShouldBe(
        [
            new Acknowledgement(0, 1, 1),
            new Acknowledgement(1, 1, 1)
        ]);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, false)]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, true)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce, true)]
    public async Task ConnectionLost_ShouldStopOldReaderAndDiscardBufferedDeliveries_BeforeReconnecting(
        MqttQualityOfServiceLevel qualityOfServiceLevel,
        bool blockWriter)
    {
        await using ReconnectConsumerHarness harness = new(qualityOfServiceLevel);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(1);

        Task delivering = blockWriter ? harness.DeliverAsync(2) : Task.CompletedTask;
        harness.PendingReceive = delivering;
        harness.LoseConnection();

        await Task.WhenAny(harness.Behavior.Stopping.Task, harness.Reconnecting.Task).WaitAsync(ReconnectTimeout);
        harness.Behavior.Stopping.Task.IsCompleted.ShouldBeTrue();
        harness.Reconnecting.Task.IsCompleted.ShouldBeFalse();

        if (blockWriter)
        {
            await delivering.WaitAsync(ReconnectTimeout);
            harness.Received.Last().ProcessingFailed.ShouldBeTrue();
        }

        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldAllBe(acknowledgement => acknowledgement.ReceivedConnection == acknowledgement.AcknowledgedConnection);
        harness.Acknowledged.ShouldBe([new Acknowledgement(2, 2, 2)]);
        harness.Disconnections.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestStop_ShouldBeIgnoredAndLetConsumerRecover_WhenProcessingFailsAfterReconnection(bool isConnectionLost)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        CancellationToken processingToken = harness.Consumer.RequestHandler.ProcessingToken;

        Task reconnecting = Task.CompletedTask;

        if (isConnectionLost)
            harness.LoseConnection();
        else
            reconnecting = harness.Client.ReconnectAsync().AsTask();

        // The processing canceled by the lost connection fails before the consumer is started again
        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        harness.Consumer.RequestHandler.RequestStop(null, processingToken);

        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        await reconnecting.WaitAsync(ReconnectTimeout);

        // Or afterwards
        harness.Consumer.RequestHandler.RequestStop(null, processingToken);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);

        harness.Client.Status.ShouldBe(ClientStatus.Initialized);

        // The current processing can still stop it
        harness.Consumer.RequestHandler.RequestStop(null, harness.Consumer.RequestHandler.ProcessingToken);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, ReconnectTimeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLost_ShouldReportStartedUntilConsumingAgain(bool isReconnectionPending)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);

        if (isReconnectionPending)
        {
            await harness.Consumer.TriggerReconnectAsync();
            await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);
        }

        TaskCompletionSource releaseConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.PendingReceive = releaseConnection.Task;
        harness.LoseConnection();

        // Longer than the interval of the connection checks
        await Task.Delay(700);
        harness.Disconnections.ShouldBe(1);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await harness.Reconnecting.Task.WaitAsync(ReconnectTimeout);

        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        TaskCompletionSource subscribing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.BeforeSubscribe = () =>
        {
            subscribing.TrySetResult();

            return releaseSubscription.Task;
        };
        releaseConnection.SetResult();
        await subscribing.Task.WaitAsync(ReconnectTimeout);

        // Not connected yet, since the broker doesn't deliver until the topics are subscribed again
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Started);

        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);

        // Already consuming, even if the topics aren't subscribed again yet
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);

        releaseSubscription.SetResult();
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        harness.Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StartAsync_ShouldReadFromAllChannelsAfterReconnection_WhenConnectionIsLost(int degreeOfParallelism)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce, degreeOfParallelism);
        await harness.ConnectAsync();
        await harness.DeliverAsync(0);
        await harness.Behavior.FirstStarted.Task.WaitAsync(ReconnectTimeout);
        harness.LoseConnection();
        await harness.Behavior.Stopping.Task.WaitAsync(ReconnectTimeout);

        // The processing canceled by the lost connection is still running
        await harness.Consumer.StartAsync().AsTask().WaitAsync(ReconnectTimeout);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);

        await harness.DeliverAsync(1);
        await harness.DeliverAsync(2);

        await harness.Behavior.BufferedMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Fact]
    public async Task ConnectionLost_ShouldDiscardEarlyDelivery_WhenConnectionDropsBeforeConnectedNotification()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.AtLeastOnce);
        harness.ReceiveBeforeConnected(1, true);

        await harness.ConnectAsync();
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([2]);
        harness.Acknowledged.ShouldBe([new Acknowledgement(2, 2, 2)]);
        harness.Disconnections.ShouldBe(1);
    }

    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
    public async Task CommitAsync_ShouldAllowRecovery_WhenConnectionIsLostDuringAcknowledgement(MqttQualityOfServiceLevel qualityOfServiceLevel)
    {
        await using ReconnectConsumerHarness harness = new(qualityOfServiceLevel);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        harness.LoseConnectionDuringAcknowledgement();
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldBe([new Acknowledgement(2, 2, 2)]);
        harness.Disconnections.ShouldBe(1);
    }

    [Fact]
    public async Task CommitAsync_ShouldAllowRecovery_WhenQoS2AcknowledgementFailsBeforeConnectionLossIsNoticed()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.Behavior.ReleaseFirst.TrySetResult(true);

        // The transport is lost while the client still reports the connection as alive
        harness.FailAcknowledgementOnce(new MqttCommunicationException("Broken pipe"));
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await AsyncTestingUtil.WaitAsync(() => !harness.Behavior.Processed.IsEmpty || harness.Behavior.CommitFailure.Task.IsCompleted);
        harness.LoseConnection();
        await harness.Reconnected.Task.WaitAsync(ReconnectTimeout);
        await harness.DeliverAsync(2);
        await harness.Behavior.FreshMessageProcessed.Task.WaitAsync(ReconnectTimeout);
        await harness.Consumer.StopAsync().AsTask().WaitAsync(ReconnectTimeout);

        harness.Behavior.CommitFailure.Task.IsCompleted.ShouldBeFalse();
        harness.Behavior.Processed.ShouldBe([0, 2]);
        harness.Acknowledged.ShouldBe([new Acknowledgement(2, 2, 2)]);
        harness.Disconnections.ShouldBe(1);
    }

    [Fact]
    public async Task CommitAsync_ShouldPreserveQoS2AcknowledgementFailure_WhenTransportIsStillConnected()
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        InvalidOperationException failure = new("Acknowledgement failed while still connected.");
        harness.BeforeAcknowledge = () => throw failure;
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        Exception actualFailure = await harness.Behavior.CommitFailure.Task.WaitAsync(ReconnectTimeout);

        actualFailure.ShouldBeSameAs(failure);
        harness.Acknowledged.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_ShouldDisconnect_WhenQoS2AcknowledgementFailureIsHandled(bool timeout)
    {
        await using ReconnectConsumerHarness harness = new(MqttQualityOfServiceLevel.ExactlyOnce);
        harness.Behavior.ReleaseFirst.TrySetResult(true);
        harness.Behavior.RollbackFailedCommit = true;
        harness.BeforeAcknowledge = () => throw (timeout
            ? new OperationCanceledException("Acknowledgement timed out.")
            : new InvalidOperationException("Acknowledgement failed while still connected."));
        await harness.ConnectAsync();

        await harness.DeliverAsync(0);
        await AsyncTestingUtil.WaitAsync(() => harness.Client.Status == ClientStatus.Disconnected, ReconnectTimeout);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Acknowledged.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1, null, 2)]
    [InlineData(3, null, 2)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 4, 4)]
    [InlineData(4, 1, 1)]
    [InlineData(4, 4, 4)]
    [InlineData(4, 7, 7)]
    public async Task Consume_ShouldApplyBackpressurePerChannel_BeforeAndAfterReconnect(
        int degreeOfParallelism,
        int? configuredLimit,
        int expectedCapacity)
    {
        await using BackpressureConsumerHarness harness = new(degreeOfParallelism, configuredLimit);

        for (int connection = 0; connection < 2; connection++)
        {
            int messageCount = (degreeOfParallelism * (expectedCapacity + 1)) + 1;
            harness.Behavior.Reset(messageCount);
            harness.Acknowledged.Clear();
            await harness.ConnectAsync();
            await FillBuffersAsync(harness, degreeOfParallelism, expectedCapacity);

            Task writing = harness.DeliverAsync(messageCount - 1);

            writing.IsCompleted.ShouldBeFalse();
            harness.Acknowledged.ShouldBeEmpty();
            harness.Behavior.Processed.ShouldBeEmpty();

            // Releasing only the target channel must be enough to admit its pending write
            harness.Behavior.Release(0);
            await writing.WaitAsync(BackpressureTimeout);
            harness.Behavior.ReleaseAll();
            await harness.Behavior.AllProcessed.Task.WaitAsync(BackpressureTimeout);
            await harness.Client.DisconnectAsync().AsTask().WaitAsync(BackpressureTimeout);

            harness.Behavior.Processed.Order().ShouldBe(Enumerable.Range(0, messageCount));
            harness.Acknowledged.Order().ShouldBe(Enumerable.Range(0, messageCount));

            for (int channel = 0; channel < degreeOfParallelism; channel++)
            {
                int channelIndex = channel;
                harness.Behavior.Processed.Where(number => number % degreeOfParallelism == channelIndex)
                    .ShouldBe(Enumerable.Range(0, messageCount).Where(number => number % degreeOfParallelism == channelIndex));
            }
        }
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(3, 1)]
    [InlineData(3, 4)]
    public async Task DisconnectAsync_ShouldReleaseWriterAndDiscardBufferedDeliveries_WhenConfiguredBuffersAreFull(
        int degreeOfParallelism,
        int backpressureLimit)
    {
        await using BackpressureConsumerHarness harness = new(degreeOfParallelism, backpressureLimit);
        harness.Behavior.Reset(degreeOfParallelism);
        await harness.ConnectAsync();
        await FillBuffersAsync(harness, degreeOfParallelism, backpressureLimit);

        Task writing = harness.DeliverAsync(degreeOfParallelism * (backpressureLimit + 1));
        writing.IsCompleted.ShouldBeFalse();
        harness.PendingReceive = writing;

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        disconnecting.IsCompleted.ShouldBeFalse();
        writing.IsCompleted.ShouldBeFalse();
        harness.Acknowledged.ShouldBeEmpty();

        harness.Behavior.ReleaseAll();
        await writing.WaitAsync(BackpressureTimeout);

        harness.Received.Last().ProcessingFailed.ShouldBeTrue();
        harness.Received.Last().AutoAcknowledge.ShouldBeFalse();
        await disconnecting.WaitAsync(BackpressureTimeout);

        harness.Behavior.Processed.Order().ShouldBe(Enumerable.Range(0, degreeOfParallelism));
        harness.Acknowledged.Order().ShouldBe(Enumerable.Range(0, degreeOfParallelism));
    }

    [Theory]
    [InlineData(true, ConsumerStatus.Connected)]
    [InlineData(false, ConsumerStatus.Started)]
    public async Task StartAsync_ShouldReportConnectedOnlyIfStillConnected_WhenTopicsWereSubscribed(
        bool isConnected,
        ConsumerStatus expectedStatus)
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        await harness.Client.ConnectAsync().AsTask().WaitAsync(ReconnectTimeout);

        // Subscribed before the consumer is started (the Connected event isn't raised yet), then possibly disconnected without the
        // loss of the connection being handled yet
        await harness.Client.Subscribed.InvokeAsync(harness.Client);
        harness.IsNativeClientConnected = isConnected;

        await harness.Consumer.StartAsync();

        harness.Consumer.StatusInfo.Status.ShouldBe(expectedStatus);
    }

    [Fact]
    public async Task Dispose_ShouldNotThrow_WhenCalledTwice()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);
        harness.Consumer.Dispose();

        Action act = harness.Consumer.Dispose;

        act.ShouldNotThrow();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The substitute returns the current state")]
    public async Task Constructor_ShouldStartConsumerOnceClientIsInitializedAndConnected(bool isInitializedFirst)
    {
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .Consume(endpoint => endpoint.ConsumeFrom("topic"))
            .Build();
        bool isConnected = false;
        IMqttClient nativeClient = Substitute.For<IMqttClient>();
        nativeClient.IsConnected.Returns(_ => isConnected);

        // The events of the connection are raised by the test
        nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());

            return new MqttClientConnectResult();
        });
        await using MqttClientWrapper client = new(
            "test",
            nativeClient,
            configuration,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([]);
        using FinalizableMqttConsumer consumer = new(
            client,
            configuration,
            behaviors,
            MqttServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<MqttConsumer>>());

        // The native client connects in the background and can notify it before the client is initialized
        await client.Connected.InvokeAsync(client);
        consumer.Started.ShouldBeFalse();

        await client.ConnectAsync().AsTask().WaitAsync(BackpressureTimeout);
        client.Status.ShouldBe(ClientStatus.Initialized);
        consumer.Started.ShouldBeFalse();

        isConnected = true;
        await (isInitializedFirst ? client.Connected : client.Initialized).InvokeAsync(client);
        consumer.Started.ShouldBeTrue();
        isConnected = false;
    }

    [Fact]
    public async Task Dispose_ShouldReleaseClientOnlyWhenDisposing()
    {
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .Consume(endpoint => endpoint.ConsumeFrom("topic"))
            .Build();
        IMqttClient nativeClient = Substitute.For<IMqttClient>();
        nativeClient.IsConnected.Returns(true);
        await using MqttClientWrapper client = new(
            "test",
            nativeClient,
            configuration,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([]);
        FinalizableMqttConsumer consumer = new(
            client,
            configuration,
            behaviors,
            MqttServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<MqttConsumer>>());

        consumer.DisposeFromFinalizer();

        // The consumer still handles the Initialized event, starting and failing since the client isn't initialized
        AggregateException exception = await Should.ThrowAsync<AggregateException>(() => client.Initialized.InvokeAsync(client).AsTask());
        exception.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();

        consumer.Dispose();

        await Should.NotThrowAsync(() => client.Initialized.InvokeAsync(client).AsTask());
    }

    [Fact]
    public async Task EndpointsConfiguration_ShouldReturnConsumerEndpoints()
    {
        await using UnconnectedConsumerHarness harness = new(MqttProtocolVersion.V500);

        IReadOnlyCollection<MqttConsumerEndpointConfiguration> endpoints = harness.Consumer.EndpointsConfiguration;

        endpoints.ShouldBeSameAs(harness.Consumer.Configuration.ConsumerEndpoints);
        endpoints.ShouldHaveSingleItem().Topics.ShouldBe(["topic"]);
    }

    private static async Task FillBuffersAsync(BackpressureConsumerHarness harness, int degreeOfParallelism, int capacity)
    {
        for (int number = 0; number < degreeOfParallelism; number++)
        {
            await harness.DeliverAsync(number).WaitAsync(BackpressureTimeout);
        }

        await harness.Behavior.AllStarted.Task.WaitAsync(BackpressureTimeout);

        for (int number = degreeOfParallelism; number < degreeOfParallelism * (capacity + 1); number++)
        {
            await harness.DeliverAsync(number).WaitAsync(BackpressureTimeout);
        }
    }

    private sealed class BackpressureConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttConsumer _consumer;

        private Func<MqttApplicationMessageReceivedEventArgs, Task> _messageReceived = null!;

        private TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _isConnected;

        public BackpressureConsumerHarness(int degreeOfParallelism, int? backpressureLimit)
        {
            Behavior = new BackpressureBlockingBehavior(degreeOfParallelism);
            _nativeClient.IsConnected.Returns(_ => _isConnected);

            _nativeClient.When(client => client.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
                .Do(call => _messageReceived = call.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

            Func<Task> raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                await raiseConnectingAsync();
                _isConnected = true;

                return new MqttClientConnectResult();
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                await PendingReceive.WaitAsync(BackpressureTimeout);
                _isConnected = false;
            });

            _nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
                .Returns(new MqttClientSubscribeResult(0, [], "", []));

            MqttClientConfigurationBuilder builder = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("backpressure-test-broker")
                .EnableParallelProcessing(degreeOfParallelism)
                .Consume(endpoint => endpoint.ConsumeFrom("topic"));

            if (backpressureLimit.HasValue)
                builder.LimitBackpressure(backpressureLimit.Value);

            MqttClientConfiguration configuration = builder.Build();
            Client = new MqttClientWrapper(
                "backpressure-test",
                _nativeClient,
                configuration,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider.System,
                Substitute.For<ISilverbackLogger>());
            Client.Subscribed.AddHandler(_ =>
            {
                _subscribed.TrySetResult(true);

                return ValueTask.CompletedTask;
            });

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([Behavior]);
            _consumer = new MqttConsumer(
                "backpressure-test",
                Client,
                configuration,
                behaviors,
                MqttServiceProviderHelper.GetSubstitute(),
                Substitute.For<ISilverbackLogger<MqttConsumer>>());
        }

        public MqttClientWrapper Client { get; }

        public BackpressureBlockingBehavior Behavior { get; }

        public ConcurrentQueue<int> Acknowledged { get; } = new();

        public ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> Received { get; } = new();

        public Task PendingReceive { get; set; } = Task.CompletedTask;

        public async Task ConnectAsync()
        {
            _subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Client.ConnectAsync().AsTask().WaitAsync(BackpressureTimeout);
            await _subscribed.Task.WaitAsync(BackpressureTimeout);
        }

        public Task DeliverAsync(int number)
        {
            MqttApplicationMessageReceivedEventArgs eventArgs = new(
                "backpressure-test",
                new MqttApplicationMessage
                {
                    Topic = "topic",
                    Payload = new ReadOnlySequence<byte>([checked((byte)number)]),
                    QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce
                },
                new MqttPublishPacket { QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce },
                (_, _) =>
                {
                    Acknowledged.Enqueue(number);

                    return Task.CompletedTask;
                });
            Received.Enqueue(eventArgs);

            return _messageReceived(eventArgs);
        }

        public async ValueTask DisposeAsync()
        {
            Behavior.ReleaseAll();
            await Client.DisconnectAsync().AsTask().WaitAsync(BackpressureTimeout);
            _consumer.Dispose();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }
    }

    private sealed class BackpressureBlockingBehavior : IConsumerBehavior
    {
        private readonly int _degreeOfParallelism;

        private TaskCompletionSource<bool>[] _release = [];

        private int _started;

        private int _expectedMessages;

        public BackpressureBlockingBehavior(int degreeOfParallelism)
        {
            _degreeOfParallelism = degreeOfParallelism;
        }

        public int SortIndex => 0;

        public ConcurrentQueue<int> Processed { get; } = new();

        public TaskCompletionSource<bool> AllStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> AllProcessed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset(int expectedMessages)
        {
            _release =
            [
                .. Enumerable.Range(0, _degreeOfParallelism)
                    .Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
            ];
            _started = 0;
            _expectedMessages = expectedMessages;
            Processed.Clear();
            AllStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AllProcessed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release(int channel) => _release[channel].TrySetResult(true);

        public void ReleaseAll()
        {
            foreach (TaskCompletionSource<bool> release in _release)
            {
                release.TrySetResult(true);
            }
        }

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage!.ReadByte();

                if (number < _degreeOfParallelism)
                {
                    if (Interlocked.Increment(ref _started) == _degreeOfParallelism)
                        AllStarted.TrySetResult(true);

                    await _release[number].Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                }

                await context.Consumer.CommitAsync(context.Envelope.BrokerMessageIdentifier);
                Processed.Enqueue(number);

                if (Processed.Count == _expectedMessages)
                    AllProcessed.TrySetResult(true);
            }
        }
    }

    private sealed class ReconnectConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttQualityOfServiceLevel _qualityOfServiceLevel;

        private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Func<MqttApplicationMessageReceivedEventArgs, Task> _messageReceived = null!;

        private TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _connection;

        private bool _isConnected;

        public ReconnectConsumerHarness(MqttQualityOfServiceLevel qualityOfServiceLevel, int degreeOfParallelism = 1)
        {
            _qualityOfServiceLevel = qualityOfServiceLevel;
            _nativeClient.IsConnected.Returns(_ =>
            {
                BeforeIsConnectedRead?.Invoke();

                return _isConnected;
            });

            _nativeClient.When(client => client.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
                .Do(call => _messageReceived = call.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

            Func<Task> raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                if (_connection > 0)
                    Reconnecting.TrySetResult(true);

                // The consumer starts right away if the client is already connected when it's initialized, before the Connected event
                if (BeforeConnected != null)
                    await _initialized.Task;

                // Like MQTTnet
                await PendingReceive.WaitAsync(ReconnectTimeout);
                await raiseConnectingAsync();
                Interlocked.Increment(ref _connection);
                _isConnected = true;

                if (BeforeConnected != null)
                    await BeforeConnected();

                return new MqttClientConnectResult();
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                _isConnected = false;
                await PendingReceive.WaitAsync(ReconnectTimeout);
            });

            _nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                if (BeforeSubscribe != null)
                    await BeforeSubscribe();

                return new MqttClientSubscribeResult(0, [], "", []);
            });

            MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("reconnect-test-broker")
                .WithClientId("reconnect-test")
                .EnableParallelProcessing(degreeOfParallelism)
                .LimitBackpressure(1)
                .Consume(endpoint => endpoint.ConsumeFrom("topic"))
                .Build();
            Client = new MqttClientWrapper(
                "reconnect-test",
                _nativeClient,
                configuration,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider.System,
                Substitute.For<ISilverbackLogger>());

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([Behavior]);
            Client.Disconnected.AddHandler(_ =>
            {
                Disconnections++;

                return ValueTask.CompletedTask;
            });

            Consumer = new ReconnectConsumer(
                "reconnect-test",
                Client,
                configuration,
                behaviors,
                MqttServiceProviderHelper.GetSubstitute(),
                Substitute.For<ISilverbackLogger<MqttConsumer>>());

            // Added after the consumer, whose own handlers start it and update its status
            Client.Initialized.AddHandler(_ =>
            {
                _initialized.TrySetResult();

                return ValueTask.CompletedTask;
            });

            Client.Subscribed.AddHandler(_ =>
            {
                _subscribed.TrySetResult(true);

                if (_connection > 1)
                    Reconnected.TrySetResult(true);

                return ValueTask.CompletedTask;
            });
        }

        public MqttClientWrapper Client { get; }

        public ReconnectConsumer Consumer { get; }

        public ReconnectBlockingBehavior Behavior { get; } = new();

        public ConcurrentQueue<Acknowledgement> Acknowledged { get; } = new();

        public ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> Received { get; } = new();

        public Task PendingReceive { get; set; } = Task.CompletedTask;

        public Action? BeforeAcknowledge { get; set; }

        public Action? BeforeIsConnectedRead { get; set; }

        public Func<Task>? BeforeConnected { get; set; }

        public Func<Task>? BeforeSubscribe { get; set; }

        public TaskCompletionSource<bool> Reconnecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Reconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Disconnections { get; private set; }

        public void LoseConnection() => _isConnected = false;

        public void LoseConnectionDuringAcknowledgement() => BeforeAcknowledge = () =>
        {
            BeforeAcknowledge = null;
            LoseConnection();
            throw new InvalidOperationException("Connection lost during acknowledgement.");
        };

        public void FailAcknowledgementOnce(Exception exception) => BeforeAcknowledge = () =>
        {
            BeforeAcknowledge = null;
            throw exception;
        };

        public void ReceiveBeforeConnected(byte number, bool loseConnection = false) => BeforeConnected = async () =>
        {
            BeforeConnected = null;
            await DeliverAsync(number);

            if (loseConnection)
                LoseConnection();
        };

        public async Task ConnectAsync()
        {
            _subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Client.ConnectAsync().AsTask().WaitAsync(ReconnectTimeout);
            await _subscribed.Task.WaitAsync(ReconnectTimeout);
        }

        public Task DeliverAsync(byte number)
        {
            int connection = _connection;
            MqttApplicationMessageReceivedEventArgs eventArgs = new(
                "reconnect-test",
                new MqttApplicationMessage
                {
                    Topic = "topic",
                    Payload = new ReadOnlySequence<byte>([number]),
                    QualityOfServiceLevel = _qualityOfServiceLevel
                },
                new MqttPublishPacket { QualityOfServiceLevel = _qualityOfServiceLevel },
                (_, _) =>
                {
                    if (!_isConnected)
                        throw new InvalidOperationException("The connection was lost before acknowledging the delivery.");

                    BeforeAcknowledge?.Invoke();
                    Acknowledged.Enqueue(new Acknowledgement(number, connection, _connection));

                    return Task.CompletedTask;
                });

            Received.Enqueue(eventArgs);

            return _messageReceived(eventArgs).WaitAsync(ReconnectTimeout);
        }

        public async ValueTask DisposeAsync()
        {
            Behavior.ReleaseFirst.TrySetResult(true);
            BeforeConnected = null;
            PendingReceive = Task.CompletedTask;
            await Client.DisconnectAsync().AsTask().WaitAsync(ReconnectTimeout);
            Consumer.Dispose();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }
    }

    private sealed class ReconnectConsumer : MqttConsumer
    {
        public ReconnectConsumer(
            string name,
            IMqttClientWrapper client,
            MqttClientConfiguration configuration,
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
            IServiceProvider serviceProvider,
            ISilverbackLogger<MqttConsumer> logger)
            : base(name, client, configuration, behaviorsProvider, serviceProvider, logger)
        {
        }

        public Func<Task>? OnReadingStarted { get; set; }

        protected override async ValueTask StartCoreAsync()
        {
            await base.StartCoreAsync();

            if (OnReadingStarted != null)
                await OnReadingStarted();
        }
    }

    private sealed class ReconnectBlockingBehavior : IConsumerBehavior
    {
        private int _isFirstAttemptRolledBack;

        private int _canceledAttempts;

        private ConsumerPipelineContext? _firstContext;

        public int SortIndex => 0;

        public Func<Task>? BeforeProcessing { get; set; }

        public bool RollbackFirstAttempt { get; set; }

        public bool RollbackFailedCommit { get; set; }

        public bool StopBeforeRollback { get; set; }

        public bool RollbackCanceledProcessing { get; set; }

        public int CanceledAttempts => _canceledAttempts;

        public TaskCompletionSource<bool> CanceledProcessingRetried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ExpectedMessages { get; set; } = 3;

        public TaskCompletionSource<Exception> CommitFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> AllProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> BufferedMessageProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> FreshMessageProcessed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<int> Processed { get; } = new();

        // Requested while the first message is still being processed, as when another message of its batch fails
        public void RequestStop() => _firstContext!.Incarnation.RequestStop(_firstContext.Envelope.BrokerMessageIdentifier);

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                int number = context.Envelope.RawMessage!.ReadByte();

                if (BeforeProcessing != null)
                    await BeforeProcessing();

                if (number == 0)
                {
                    _firstContext = context;
                    using CancellationTokenRegistration registration = cancellationToken.Register(() => Stopping.TrySetResult(true));
                    FirstStarted.TrySetResult(true);
                    await ReleaseFirst.Task.WaitAsync(ReconnectTimeout, CancellationToken.None);

                    // Roll back like a retry error policy, to be processed again
                    if (RollbackFirstAttempt && Interlocked.Exchange(ref _isFirstAttemptRolledBack, 1) == 0)
                    {
                        if (StopBeforeRollback)
                            context.Incarnation.RequestStop(context.Envelope.BrokerMessageIdentifier);

                        await context.Consumer.RollbackAsync(context.Envelope.BrokerMessageIdentifier);
                        return;
                    }
                }

                // Roll back the processing canceled by the consumer stop, as the transaction handler does
                if (RollbackCanceledProcessing && cancellationToken.IsCancellationRequested)
                {
                    if (Interlocked.Increment(ref _canceledAttempts) > 1)
                        CanceledProcessingRetried.TrySetResult(true);

                    await context.Consumer.RollbackAsync(context.Envelope.BrokerMessageIdentifier);
                    return;
                }

                try
                {
                    await context.Consumer.CommitAsync(context.Envelope.BrokerMessageIdentifier);
                }
                catch (Exception ex)
                {
                    CommitFailure.TrySetResult(ex);

                    // Handle the failure like a retry error policy
                    if (RollbackFailedCommit)
                    {
                        await context.Consumer.RollbackAsync(context.Envelope.BrokerMessageIdentifier);
                        return;
                    }

                    throw;
                }

                Processed.Enqueue(number);

                if (Processed.Count == ExpectedMessages)
                    AllProcessed.TrySetResult(true);

                if (number == 1)
                    BufferedMessageProcessed.TrySetResult(true);
                else if (number == 2)
                    FreshMessageProcessed.TrySetResult(true);
            }
        }
    }

    private sealed class UnconnectedConsumerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly ConsumerChannel _channel = new(1, 0, Substitute.For<ISilverbackLogger>());

        public UnconnectedConsumerHarness(MqttProtocolVersion protocolVersion)
        {
            _nativeClient.IsConnected.Returns(_ => IsNativeClientConnected);

            // The native connection never completes, so that the connection loop doesn't change the state set by the tests
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());

                return new MqttClientConnectResult();
            });

            MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("unconnected-test-broker")
                .WithClientId("unconnected-test")
                .UseProtocolVersion(protocolVersion)
                .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("topic"))
                .Build();
            Client = new MqttClientWrapper(
                "unconnected-test",
                _nativeClient,
                configuration,
                Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider.System,
                Substitute.For<ISilverbackLogger>());

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([Behavior]);
            Consumer = new MqttConsumer(
                "unconnected-test",
                Client,
                configuration,
                behaviors,
                MqttServiceProviderHelper.GetSubstitute(),
                Substitute.For<ISilverbackLogger<MqttConsumer>>());
        }

        public MqttClientWrapper Client { get; }

        public MqttConsumer Consumer { get; }

        public bool IsNativeClientConnected { get; set; }

        public HeadersCapturingBehavior Behavior { get; } = new();

        public ConsumedApplicationMessage CreateMessage(MqttApplicationMessage applicationMessage)
        {
            applicationMessage.Payload = new ReadOnlySequence<byte>([42]);

            return new ConsumedApplicationMessage(
                new MqttApplicationMessageReceivedEventArgs(
                    "unconnected-test",
                    applicationMessage,
                    new MqttPublishPacket(),
                    (_, _) => Task.CompletedTask),
                _channel,
                0);
        }

        public async ValueTask DisposeAsync()
        {
            Consumer.Dispose();
            _channel.Dispose();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }
    }

    private sealed class HeadersCapturingBehavior : IConsumerBehavior
    {
        public int SortIndex => 0;

        public Action<ConsumerPipelineContext>? OnHandle { get; set; }

        public IReadOnlyCollection<MessageHeader>? Headers { get; private set; }

        public IBrokerMessageIdentifier? Identifier { get; private set; }

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            Headers = [.. context.Envelope.Headers];
            Identifier = context.Envelope.BrokerMessageIdentifier;
            OnHandle?.Invoke(context);

            return ValueTask.CompletedTask;
        }
    }

    private sealed record Acknowledgement(int Message, int ReceivedConnection, int AcknowledgedConnection);

    private sealed class FinalizableMqttConsumer : MqttConsumer
    {
        public FinalizableMqttConsumer(
            IMqttClientWrapper client,
            MqttClientConfiguration configuration,
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
            IServiceProvider serviceProvider,
            ISilverbackLogger<MqttConsumer> logger)
            : base("test", client, configuration, behaviorsProvider, serviceProvider, logger)
        {
        }

        public bool Started => IsStarted;

        public void DisposeFromFinalizer() => Dispose(false);
    }
}
