// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Packets;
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
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public partial class MqttClientWrapperTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ConnectionMonitorInterval = TimeSpan.FromMilliseconds(500);

    [Theory]
    [InlineData(MqttClientSubscribeResultCode.NotAuthorized)]
    [InlineData(MqttClientSubscribeResultCode.UnspecifiedError)] // The only failure code of MQTT 3.1.1 (0x80)
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified to simulate a following subscription")]
    public async Task SubscribeAsync_ShouldLogAndExcludeTopicFiltersRejectedByBroker(MqttClientSubscribeResultCode resultCode)
    {
        bool reject = true;
        IMqttClient nativeClient = Substitute.For<IMqttClient>();
        nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            MqttClientSubscribeOptions options = call.Arg<MqttClientSubscribeOptions>();

            return Task.FromResult(
                new MqttClientSubscribeResult(
                    0,
                    [
                        new MqttClientSubscribeResultItem(options.TopicFilters[0], MqttClientSubscribeResultCode.GrantedQoS1),
                        new MqttClientSubscribeResultItem(options.TopicFilters[1], reject ? resultCode : MqttClientSubscribeResultCode.GrantedQoS0),
                        new MqttClientSubscribeResultItem(options.TopicFilters[2], MqttClientSubscribeResultCode.GrantedQoS0)
                    ],
                    "",
                    []));
        });

        LoggerSubstitute<MqttClientWrapperTests> loggerSubstitute = new(LogLevel.Trace);
        SilverbackLogger<MqttClientWrapperTests> logger = new(new MappedLevelsLogger<MqttClientWrapperTests>([], loggerSubstitute));
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .WithClientId("test-client")
            .Consume(endpoint => endpoint.ConsumeFrom("topic1", "topic2/#", "topic3"))
            .Build();
        MqttClientWrapper client = new("client1", nativeClient, configuration, Substitute.For<IBrokerClientCallbacksInvoker>(), TimeProvider.System, logger);

        client.SubscribedTopicsFilters.Select(filter => filter.Topic).ShouldBe(["topic1", "topic2/#", "topic3"]);

        await client.SubscribeAsync();

        client.SubscribedTopicsFilters.Select(filter => filter.Topic).ShouldBe(["topic1", "topic3"]);
        loggerSubstitute.Received(
            LogLevel.Error,
            null,
            $"Subscription to topic2/# rejected by the broker with result code {resultCode} | ClientName: client1, ClientId: test-client",
            4042);

        // A following subscription (e.g. after reconnecting) resets the rejected filters
        reject = false;
        await client.SubscribeAsync();

        client.SubscribedTopicsFilters.Select(filter => filter.Topic).ShouldBe(["topic1", "topic2/#", "topic3"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ConnectAsync_ShouldRaiseSubscribed_UnlessBrokerRejectsAllTopicFilters(bool rejectAll, bool expectedSubscribed)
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
        bool subscribed = false;
        client.Subscribed.AddHandler(_ =>
        {
            subscribed = true;
            return ValueTask.CompletedTask;
        });

        await client.ConnectAsync();

        // The connected callbacks are invoked after the Subscribed event
        await WaitUntilAsync(() => callbacksInvoker.ReceivedCalls().Any(call =>
            call.GetMethodInfo().IsGenericMethod &&
            call.GetMethodInfo().GetGenericArguments()[0] == typeof(IMqttClientConnectedCallback)));

        subscribed.ShouldBe(expectedSubscribed);
        client.SubscribedTopicsFilters.Select(filter => filter.Topic).ShouldBe(rejectAll ? [] : ["topic1"]);
        client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldUnsubscribeBeforeDisconnecting()
    {
        await using SubscriberHarness harness = new();
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
        harness.UnsubscribedTopicFilters.ShouldBe(["$share/group/topic1", "topic2"]);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task DisconnectAsync_ShouldRaiseConnectionClosing_BetweenCallbackAndNativeCalls()
    {
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);
        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientDisconnectingCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(_ =>
            {
                harness.NativeCalls.Enqueue("Callback");
                return ValueTask.CompletedTask;
            });
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            harness.NativeCalls.Enqueue("Closing");
            return ValueTask.CompletedTask;
        });

        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Callback", "Closing", "Unsubscribe", "Disconnect"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task DisconnectAsync_ShouldInvokeAllDisconnectingCallbacksAndDisconnect_WhenSomeFail(int failuresCount)
    {
        List<IMqttClientDisconnectingCallback> callbacks = [];

        for (int i = 0; i < failuresCount; i++)
        {
            IMqttClientDisconnectingCallback failingCallback = Substitute.For<IMqttClientDisconnectingCallback>();
            failingCallback.OnClientDisconnectingAsync(Arg.Any<MqttClientDisconnectingCallbackContext>())
                .Returns(Task.FromException(new InvalidOperationException($"Callback {i} failed.")));
            callbacks.Add(failingCallback);
        }

        IMqttClientDisconnectingCallback lastCallback = Substitute.For<IMqttClientDisconnectingCallback>();
        callbacks.Add(lastCallback);
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientDisconnectingCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(call => InvokeAllAsync(call.Arg<Func<IMqttClientDisconnectingCallback, Task>>()));
        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);
        await harness.ConnectAsync();

        async ValueTask InvokeAllAsync(Func<IMqttClientDisconnectingCallback, Task> action)
        {
            foreach (IMqttClientDisconnectingCallback callback in callbacks)
            {
                await action.Invoke(callback);
            }
        }

        Exception exception = await Should.ThrowAsync<Exception>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        IReadOnlyList<Exception> failures = exception is AggregateException aggregateException ? aggregateException.InnerExceptions : [exception];
        failures.ShouldAllBe(failure => failure is BrokerClientCallbackInvocationException);
        failures.Select(failure => failure.InnerException?.Message)
            .ShouldBe(Enumerable.Range(0, failuresCount).Select(i => $"Callback {i} failed."));
        await lastCallback.Received(1).OnClientDisconnectingAsync(
            new MqttClientDisconnectingCallbackContext(new MqttClientInfo(harness.Client.Name, harness.Client.Configuration)));
        harness.Logger.Received(
            LogLevel.Error,
            typeof(BrokerClientCallbackInvocationException),
            eventId: IntegrationLogEvents.CallbackError.EventId.Id,
            expectedCount: failuresCount);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Client.IsConnected.ShouldBeFalse();
    }

    // The consumer completes its channels when the event is raised: with a new connection nobody would read the messages received
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task DisconnectAsync_ShouldNotConnectAgain_WhenConnectionIsLostWhileRaisingConnectionClosing()
    {
        await using SubscriberHarness harness = new();
        harness.Client.ConnectionClosing.AddHandler(async _ =>
        {
            harness.DropConnection();
            harness.TimeProvider.Advance(ConnectionMonitorInterval);

            // Leaves a connection attempt made by mistake the time to run
            await Task.Delay(50);
        });
        await harness.ConnectAsync();
        await harness.TimeProvider.WaitForStartedTimersAsync(1);

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.ConnectionAttempts.ShouldBe(1);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // The session of the consumer ends with it: one opened by the attempt in progress would never end
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task DisconnectAsync_ShouldRaiseConnectionClosingAfterConnectionAttemptInProgress()
    {
        await using SubscriberHarness harness = new();
        bool? isConnected = null;
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            isConnected = harness.Client.IsConnected;
            return ValueTask.CompletedTask;
        });
        harness.BlockNextConnection();
        await harness.Client.ConnectAsync();
        await harness.ConnectionStarted.Task.WaitAsync(Timeout);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await Task.Delay(50);
        isConnected.ShouldBeNull();

        harness.ReleaseConnection();
        await disconnecting.WaitAsync(Timeout);

        isConnected.ShouldBe(true);
        harness.Client.IsConnected.ShouldBeFalse();
    }

    // The session of a lost connection must end as well
    [Fact]
    public async Task DisconnectAsync_ShouldRaiseConnectionClosing_WhenNotConnected()
    {
        await using SubscriberHarness harness = new();
        int closingCount = 0;
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            closingCount++;
            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();
        harness.LoseConnection();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        closingCount.ShouldBe(1);
        harness.NativeCalls.ToArray().ShouldBe(["Subscribe"]);
    }

    // The consumer ended its session already: with the connection left open, or the client left initialized, it would receive nothing
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "The handler must stop failing for the next connection")]
    public async Task DisconnectAsync_ShouldThrowAndDisconnect_WhenItFailsSinceConnectionClosing(
        bool isHandlerFailing,
        bool isNativeDisconnectFailing)
    {
        await using SubscriberHarness harness = new();
        InvalidOperationException handlerException = new("The handler failed.");
        MqttCommunicationException nativeException = new("Broken pipe");
        bool isFailing = isHandlerFailing;
        harness.Client.ConnectionClosing.AddHandler(_ => isFailing ? throw handlerException : ValueTask.CompletedTask);
        await harness.ConnectAsync();

        // The client is disconnected even if it fails, like MQTTnet when the packet can't be sent
        if (isNativeDisconnectFailing)
        {
            harness.DisconnectException = nativeException;
            harness.OnDisconnecting = harness.DropConnection;
        }

        Exception exception = await Should.ThrowAsync<Exception>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        if (isHandlerFailing && isNativeDisconnectFailing)
            exception.ShouldBeOfType<AggregateException>().InnerExceptions.ShouldBe([handlerException, nativeException]);
        else
            exception.ShouldBe(isHandlerFailing ? handlerException : nativeException);

        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Client.IsConnected.ShouldBeFalse();
        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);

        isFailing = false;
        harness.DisconnectException = null;
        await harness.Client.ConnectAsync();
        await WaitUntilAsync(() => harness.NativeCalls.Count(call => call == "Subscribe") == 2);
        harness.Client.IsConnected.ShouldBeTrue();
    }

    // The native client waits for the messages being received, which are released by the handler of the consumer
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task DisconnectAsync_ShouldInvokeAllConnectionClosingHandlersBeforeDisconnecting_WhenPreviousHandlerFails(
        bool isFailingAsynchronously)
    {
        await using SubscriberHarness harness = new();
        InvalidOperationException failure = new("The handler failed.");
        harness.Client.ConnectionClosing.AddHandler(_ => isFailingAsynchronously ? ValueTask.FromException(failure) : throw failure);
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            harness.NativeCalls.Enqueue("Closing");
            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();

        Exception exception = await Should.ThrowAsync<Exception>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Closing", "Unsubscribe", "Disconnect"]);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        exception.ShouldBe(failure);
    }

    // The next connection would otherwise keep the publish queue that this one completed
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback completes before the disposal")]
    public async Task DisconnectAsync_ShouldDisconnectAndLetClientProduceAgain_WhenCancellationOfConnectionAttemptFails()
    {
        using ManualResetEventSlim releaseErrorCallback = new();
        TaskCompletionSource errorCallbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        int closingCount = 0;
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            closingCount++;
            return ValueTask.CompletedTask;
        });
        await StartConnectionAttemptAsync(harness, isConnectionLost: false);
        await using CancellationTokenRegistration registration =
            harness.ConnectionCancellationToken.Register(() => throw new InvalidOperationException("The cancellation failed."));

        harness.Produce(
            1,
            _ => { },
            _ =>
            {
                errorCallbackStarted.TrySetResult();
                releaseErrorCallback.Wait(Timeout);
            });
        Task publishing = harness.ProduceAsync(2);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await errorCallbackStarted.Task.WaitAsync(Timeout);
        (await Task.WhenAny(disconnecting, Task.Delay(100))).ShouldNotBe(disconnecting);

        releaseErrorCallback.Set();
        await disconnecting.WaitAsync(Timeout);
        await Should.ThrowAsync<ProduceException>(() => publishing.WaitAsync(Timeout));
        closingCount.ShouldBe(1);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        harness.ReleaseConnection();
        await harness.ConnectAsync();
        await harness.ProduceAsync(3).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseBrokenConnection_ShouldDisconnectNativeClientAndLetItConnectAgain_WhenSessionIsCurrent(bool isDisconnectFailing)
    {
        await using SubscriberHarness harness = new();
        ConcurrentQueue<int> openedSessions = new();
        ConcurrentQueue<int> lostSessions = new();
        harness.Client.SessionOpening.AddHandler(number =>
        {
            openedSessions.Enqueue(number);
            return ValueTask.CompletedTask;
        });
        harness.Client.ConnectionLost.AddHandler(number =>
        {
            lostSessions.Enqueue(number);
            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();
        await harness.TimeProvider.WaitForStartedTimersAsync(1);

        // The client is disconnected even if it fails, like MQTTnet when the packet can't be sent
        if (isDisconnectFailing)
        {
            harness.DisconnectException = new MqttCommunicationException("Broken pipe");
            harness.OnDisconnecting = harness.DropConnection;
        }

        harness.Client.CloseBrokenConnection(openedSessions.Single());

        await WaitUntilAsync(() => !harness.Client.IsConnected);
        harness.DisconnectException = null;
        harness.OnDisconnecting = null;
        harness.TimeProvider.Advance(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.Client.IsConnected);

        openedSessions.ShouldBe([1, 2]);
        lostSessions.ShouldBe([1]);
        harness.NativeCalls.Count(call => call == "Disconnect").ShouldBe(1);
    }

    [Fact]
    public async Task CloseBrokenConnection_ShouldLog_WhenNativeDisconnectFails()
    {
        await using SubscriberHarness harness = new();
        await harness.ConnectAsync();
        harness.DisconnectException = new MqttCommunicationException("Broken pipe");

        harness.Client.CloseBrokenConnection(1);

        await WaitUntilAsync(() => harness.NativeCalls.Contains("Disconnect"));

        // It waits for the failed attempt, which releases the semaphore
        harness.DisconnectException = null;
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        harness.Client.IsConnected.ShouldBeFalse();
        harness.Logger.Received(LogLevel.Warning, typeof(MqttCommunicationException), eventId: MqttLogEvents.ConnectError.EventId.Id);
    }

    // E.g. the client was disconnected and connected again since the acknowledgment failed
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseBrokenConnection_ShouldDoNothing_WhenAnotherSessionIsOpenOrClientIsNotConnected(bool isAnotherSessionOpen)
    {
        await using SubscriberHarness harness = new();
        await harness.ConnectAsync();
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        if (isAnotherSessionOpen)
        {
            await harness.Client.ConnectAsync();
            await WaitUntilAsync(() => harness.Client.IsConnected);
        }

        harness.Client.CloseBrokenConnection(1);
        await Task.Delay(50);

        harness.Client.IsConnected.ShouldBe(isAnotherSessionOpen);
        harness.NativeCalls.Count(call => call == "Disconnect").ShouldBe(1);
    }

    // It's called by who is awaited by the disconnection, which holds the semaphore
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task CloseBrokenConnection_ShouldNotWaitForDisconnectionInProgress()
    {
        await using SubscriberHarness harness = new();
        harness.Client.ConnectionClosing.AddHandler(async _ =>
        {
            harness.Client.CloseBrokenConnection(1);

            // Give it the time to disconnect, which it must not do before the client unsubscribed
            await Task.Delay(50);
        });
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await Task.Delay(50);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
    }

    [Theory]
    [InlineData(MqttProtocolVersion.V500, true, 0U, true)]
    [InlineData(MqttProtocolVersion.V500, false, 0U, true)]
    [InlineData(MqttProtocolVersion.V500, true, 3600U, false)]
    [InlineData(MqttProtocolVersion.V500, false, uint.MaxValue, false)]
    [InlineData(MqttProtocolVersion.V311, true, 0U, true)]
    [InlineData(MqttProtocolVersion.V311, true, 3600U, true)] // The session expiry interval doesn't exist in MQTT 3.1.1
    [InlineData(MqttProtocolVersion.V311, false, 0U, false)]
    public async Task DisconnectAsync_ShouldUnsubscribeOnlyWhenSessionEndsOnDisconnect(
        MqttProtocolVersion protocolVersion,
        bool cleanSession,
        uint sessionExpiryInterval,
        bool shouldUnsubscribe)
    {
        await using SubscriberHarness harness = new(configuration => configuration with
        {
            ProtocolVersion = protocolVersion,
            CleanSession = cleanSession,
            SessionExpiryInterval = sessionExpiryInterval
        });
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(shouldUnsubscribe ? ["Subscribe", "Unsubscribe", "Disconnect"] : ["Subscribe", "Disconnect"]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotUnsubscribe_WhenPersistentSessionIsRequested()
    {
        await using SubscriberHarness harness = new(configureBuilder: builder => builder.RequestPersistentSession());
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Disconnect"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectAsync_ShouldNotUnsubscribe_WhenNotConnected(bool connectionLost)
    {
        await using SubscriberHarness harness = new();

        if (connectionLost)
        {
            await harness.ConnectAsync();
            harness.LoseConnection();
        }
        else
        {
            harness.LoseConnection();
            await harness.Client.ConnectAsync();
        }

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(connectionLost ? ["Subscribe"] : []);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndDisconnect_WhenUnsubscribeFails()
    {
        await using SubscriberHarness harness = new();
        harness.UnsubscribeException = new InvalidOperationException("Unsubscribe failed.");
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            eventId: MqttLogEvents.UnsubscribeError.EventId.Id);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndDisconnect_WhenBrokerRejectsUnsubscription()
    {
        await using SubscriberHarness harness = new();
        harness.UnsubscribeResultCodes["$share/group/topic1"] = MqttClientUnsubscribeResultCode.NotAuthorized;
        harness.UnsubscribeResultCodes["topic2"] = MqttClientUnsubscribeResultCode.NoSubscriptionExisted;
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Logger.Received(
            LogLevel.Warning,
            null,
            "Unsubscription from $share/group/topic1 rejected by the broker with result code NotAuthorized | ClientName: client1, ClientId: test-client",
            MqttLogEvents.UnsubscriptionRejected.EventId.Id);

        // No subscription existing (e.g. rejected at subscription time) isn't reported
        harness.Logger.DidNotReceive(
            LogLevel.Warning,
            null,
            "Unsubscription from topic2 rejected by the broker with result code NoSubscriptionExisted | ClientName: client1, ClientId: test-client",
            MqttLogEvents.UnsubscriptionRejected.EventId.Id);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldLogAndDisconnect_WhenUnsubscribeTimesOut()
    {
        await using SubscriberHarness harness = new(timeout: TimeSpan.FromMilliseconds(100));
        harness.HangUnsubscribe = true;
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(MqttCommunicationTimedOutException),
            eventId: MqttLogEvents.UnsubscribeError.EventId.Id);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldUnsubscribeOnlyTopicFiltersGrantedByBroker()
    {
        await using SubscriberHarness harness = new(topics: ["$share/group/topic1", "topic2", "topic3"]);
        harness.SubscribeResultCodes["topic2"] = MqttClientSubscribeResultCode.NotAuthorized;
        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Unsubscribe", "Disconnect"]);
        harness.UnsubscribedTopicFilters.ShouldBe(["$share/group/topic1", "topic3"]);
    }

    [Theory]
    [InlineData("topic1", null)]
    [InlineData("$share/group/topic1", "$share/group/topic1")]
    public async Task DisconnectAsync_ShouldNotUnsubscribe_WhenNoSharedSubscriptionIsSubscribed(string topic, string? rejectedTopic)
    {
        await using SubscriberHarness harness = new(topics: [topic, "topic2"]);

        if (rejectedTopic != null)
            harness.SubscribeResultCodes[rejectedTopic] = MqttClientSubscribeResultCode.NotAuthorized;

        await harness.ConnectAsync();

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe", "Disconnect"]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldCompleteInFlightPublishBeforeDisconnecting()
    {
        await using ProducerHarness harness = new();
        await harness.ConnectAsync();

        Task publishing = harness.ProduceAsync(1);
        await harness.PublishStarted.Task.WaitAsync(Timeout);
        Task disconnecting = harness.Client.DisconnectAsync().AsTask();

        harness.ReleasePublish.TrySetResult(true);
        await disconnecting.WaitAsync(Timeout);
        await publishing.WaitAsync(Timeout);

        harness.PublishedBeforeDisconnect.ShouldBeTrue();
        harness.PublishCancellationToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task Produce_ShouldFailPromptlyAfterDisconnect()
    {
        await using ProducerHarness harness = new();
        await harness.ConnectAsync();
        await harness.Client.DisconnectAsync();

        await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));
    }

    [Fact]
    public async Task ConnectAsync_ShouldNotFlowCallerExecutionContextToConnectionAndPublishLoops()
    {
        Guid objectTypeId = Guid.NewGuid();
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource<bool> isCallerContextVisibleInConnectionLoop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Subscribed.AddHandler(_ =>
        {
            isCallerContextVisibleInConnectionLoop.TrySetResult(IsCallerContextVisible(objectTypeId));

            return ValueTask.CompletedTask;
        });

        await ConnectWithCallerContextAsync(harness, objectTypeId);

        TaskCompletionSource<bool> isCallerContextVisibleInPublishLoop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Produce(
            1,
            _ => isCallerContextVisibleInPublishLoop.SetResult(IsCallerContextVisible(objectTypeId)),
            isCallerContextVisibleInPublishLoop.SetException);

        (await isCallerContextVisibleInPublishLoop.Task.WaitAsync(Timeout)).ShouldBeFalse();
        (await isCallerContextVisibleInConnectionLoop.Task.WaitAsync(Timeout)).ShouldBeFalse();

        // The async local function scopes the caller's context to the connect: the message is produced from a clean context
        static async Task ConnectWithCallerContextAsync(ProducerHarness harness, Guid objectTypeId)
        {
            using Activity callerActivity = new Activity("caller").Start();
            new SilverbackContext(Substitute.For<IServiceProvider>()).SetObject(objectTypeId, new object());

            await harness.ConnectAsync();
        }
    }

    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The registration is disposed first")]
    [Fact]
    public async Task DisconnectAsync_ShouldFlushQueuedMessagesInOrder_AndRejectNewMessages()
    {
        await using ProducerHarness harness = new();

        // Keep the attempt pending, since its linked token stops being canceled once it completes
        harness.BlockConnection(reportConnected: true);
        await harness.Client.ConnectAsync();
        await harness.ConnectionStarted.Task.WaitAsync(Timeout);

        TaskCompletionSource<bool> cancellationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseCancellation = new();

        // Hold cancellation open to verify that the publish queue is already closed
        using CancellationTokenRegistration registration = harness.ConnectionCancellationToken.Register(() =>
        {
            cancellationStarted.TrySetResult(true);
            releaseCancellation.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        });

        Task first = harness.ProduceAsync(1);
        await harness.PublishStarted.Task.WaitAsync(Timeout);
        Task second = harness.ProduceAsync(2);
        Task third = harness.ProduceAsync(3);
        Task disconnecting = harness.Client.DisconnectAsync().AsTask();

        try
        {
            await cancellationStarted.Task.WaitAsync(Timeout);
            disconnecting.IsCompleted.ShouldBeFalse();
            await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(4).WaitAsync(Timeout));
        }
        finally
        {
            releaseCancellation.Set();
            harness.ReleasePublish.TrySetResult(true);
            await Task.WhenAll(first, second, third, disconnecting).WaitAsync(Timeout);
        }

        harness.Published.ToArray().ShouldBe([1, 2, 3]);
        harness.PublishedBeforeDisconnect.ShouldBeTrue();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFailEveryPendingPublish_WhenFlushTimesOut()
    {
        await using ProducerHarness harness = new(TimeSpan.FromMilliseconds(100));
        await harness.ConnectAsync();

        Task first = harness.ProduceAsync(1);
        await harness.PublishStarted.Task.WaitAsync(Timeout);
        Task second = harness.ProduceAsync(2);
        Task third = harness.ProduceAsync(3);

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<ProduceException>(() => first.WaitAsync(Timeout));
        await Should.ThrowAsync<ProduceException>(() => second.WaitAsync(Timeout));
        await Should.ThrowAsync<ProduceException>(() => third.WaitAsync(Timeout));
        harness.Published.ShouldBeEmpty();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        await harness.ProduceAsync(4).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([4]);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldFailPendingMessages_WhenConnectionIsUnavailable()
    {
        await using ProducerHarness harness = new();
        await harness.ConnectAsync();
        harness.LoseConnection();

        Task first = harness.ProduceAsync(1);
        Task second = harness.ProduceAsync(2);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<ProduceException>(() => first.WaitAsync(Timeout));
        await Should.ThrowAsync<ProduceException>(() => second.WaitAsync(Timeout));
        harness.Published.ShouldBeEmpty();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task ConnectAsync_ShouldPublishFromNewQueue_AfterGracefulDisconnect()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        await harness.ProduceAsync(1).WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        await harness.ConnectAsync();
        await harness.ProduceAsync(2).WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Published.ToArray().ShouldBe([1, 2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProduceAsync_ShouldContinuePublishing_WhenCallerCancelsPendingPublish(bool publishFails)
    {
        await using ProducerHarness harness = new();
        using CancellationTokenSource cancellation = new();
        harness.FailFirstPublish = publishFails;
        await harness.ConnectAsync();

        Task first = harness.Producer.RawProduceAsync([1], cancellationToken: cancellation.Token).AsTask();
        await harness.PublishStarted.Task.WaitAsync(Timeout);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));

        Task second = harness.ProduceAsync(2);
        harness.ReleasePublish.TrySetResult(true);
        await second.WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Published.ToArray().ShouldBe(publishFails ? [2] : [1, 2]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback completes before the harness is disposed")]
    public async Task ConnectionLost_ShouldFailPendingPublish_WhenDisconnectionCleanupAwaitsIt()
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource<bool> cleanedUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Task> publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.ConnectionLost.AddHandler(async _ =>
        {
            Task pendingPublish = await publishing.Task.WaitAsync(Timeout);
            await Should.ThrowAsync<ProduceException>(() => pendingPublish.WaitAsync(Timeout));
            harness.ConnectionAttempts.ShouldBe(1);
            cleanedUp.TrySetResult(true);
        });
        await harness.ConnectAsync();
        harness.LoseConnection();
        publishing.SetResult(harness.ProduceAsync(1));
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await cleanedUp.Task.WaitAsync(Timeout);

        // Wait until the wrapper has returned from the cleanup callback before publishing again
        await WaitUntilAsync(() => harness.ConnectionAttempts >= 2);
        harness.RestoreConnection();
        harness.ReleasePublish.TrySetResult(true);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.ProduceAsync(2).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionLost_ShouldNeitherConnectNorWaitToPublish_WhileDisconnecting(bool isRequestedByConsumer)
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int notifications = 0;

        if (!isRequestedByConsumer)
            harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task.WaitAsync(Timeout));

        harness.Client.ConnectionLost.AddHandler(_ =>
        {
            Interlocked.Increment(ref notifications);

            return ValueTask.CompletedTask;
        });
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        Task disconnecting = Task.CompletedTask;

        if (isRequestedByConsumer)
            harness.Client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.Reconnect;
        else
            disconnecting = harness.Client.DisconnectAsync().AsTask();

        harness.LoseConnection();
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        // The connection loop waits again only once the check is completed
        await harness.TimeProvider.WaitForStartedTimersAsync(3);

        harness.ConnectionAttempts.ShouldBe(1);
        notifications.ShouldBe(1);
        harness.Logger.Received(LogLevel.Warning, null, eventId: MqttLogEvents.ConnectionLost.EventId.Id, expectedCount: 1);

        if (isRequestedByConsumer)
        {
            await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));

            // The request is dropped, e.g. because the consumer is stopped by the user
            harness.Client.ConsumerState.PendingRequest = ConsumerLifecycleState.Request.None;
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

            // A message published while the lost connection is still being handled would fail
            await WaitUntilAsync(() => harness.ConnectionAttempts >= 2);
            await harness.ProduceAsync(2).WaitAsync(Timeout);
            notifications.ShouldBe(1);
            harness.ConnectionAttempts.ShouldBe(2);
            await harness.TimeProvider.WaitForStartedTimersAsync(4);
            harness.Logger.Received(LogLevel.Warning, null, eventId: MqttLogEvents.ConnectionLost.EventId.Id, expectedCount: 1);
            harness.Logger.Received(LogLevel.Information, null, eventId: MqttLogEvents.Reconnected.EventId.Id, expectedCount: 1);
        }
        else
        {
            await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));
            releaseDisconnection.SetResult();
            await disconnecting.WaitAsync(Timeout);
            harness.ConnectionAttempts.ShouldBe(1);
            notifications.ShouldBe(1);
        }

        releaseDisconnection.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task DisconnectAsync_ShouldAbortConnectionAttemptAndFailPublishOfHandler_WhenConnectionWasLost(bool isReconnecting)
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource<Task> publishingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            publishingSource.TrySetResult(harness.ProduceAsync(1));
            await releaseDisconnection.Task.WaitAsync(Timeout);
        });
        await StartConnectionAttemptAsync(harness, isConnectionLost: true);
        int attemptsBeforeDisconnect = harness.ConnectionAttempts;

        Task disconnecting = isReconnecting
            ? harness.Client.ReconnectAsync().AsTask()
            : harness.Client.DisconnectAsync().AsTask();
        Task handlerPublishing = await publishingSource.Task.WaitAsync(Timeout);

        ProduceException exception = await Should.ThrowAsync<ProduceException>(() => handlerPublishing.WaitAsync(Timeout));
        exception.InnerException.ShouldBeOfType<ProduceException>().Message
            .ShouldStartWith("Cannot publish because the MQTT client isn't connected");
        await harness.ConnectionAborted.Task.WaitAsync(Timeout);

        // The connection loop goes on until the handlers complete
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.WaitForStartedTimersAsync(3);
        harness.ReleaseConnection();
        harness.Client.IsConnected.ShouldBeFalse();
        harness.ConnectionAttempts.ShouldBe(attemptsBeforeDisconnect);

        releaseDisconnection.SetResult();
        await disconnecting.WaitAsync(Timeout);

        harness.Client.Status.ShouldBe(isReconnecting ? ClientStatus.Initialized : ClientStatus.Disconnected);
        harness.Logger.DidNotReceive(LogLevel.Warning, typeof(OperationCanceledException), eventId: MqttLogEvents.ConnectError.EventId.Id);

        if (isReconnecting)
        {
            await harness.ProduceAsync(2).WaitAsync(Timeout);
            harness.Published.ToArray().ShouldBe([2]);
        }
    }

    // Nothing was lost yet: the messages waiting for the first connection can still be sent
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task DisconnectAsync_ShouldLetHandlerPublish_WhenFirstConnectionAttemptIsInProgress()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource<Task> publishingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            Task publishing = harness.ProduceAsync(1);
            publishingSource.TrySetResult(publishing);
            await publishing.WaitAsync(Timeout);
        });
        await StartConnectionAttemptAsync(harness, isConnectionLost: false);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        Task handlerPublishing = await publishingSource.Task.WaitAsync(Timeout);

        // Gives the publish the time to fail, if it doesn't wait for the attempt
        await Task.WhenAny(handlerPublishing, Task.Delay(50));
        handlerPublishing.IsCompleted.ShouldBeFalse();
        harness.ReleaseConnection();

        await handlerPublishing.WaitAsync(Timeout);
        await disconnecting.WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([1]);
        harness.PublishedBeforeDisconnect.ShouldBeTrue();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // The connection is established again, and the disconnection accepted, right after the publish found the client not connected: it must
    // check the connection once more
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task DisconnectAsync_ShouldLetPublishComplete_WhenConnectionIsEstablishedAgainWhileChecking()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task disconnecting = Task.CompletedTask;
        harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task.WaitAsync(Timeout));
        await StartConnectionAttemptAsync(harness, isConnectionLost: true);

        // Raised once the attempt isn't in progress anymore
        harness.Client.Connected.AddHandler(_ =>
        {
            connected.TrySetResult();

            return ValueTask.CompletedTask;
        });

        harness.OnNextConnectionCheck(CompleteAttemptAndDisconnect);
        await harness.ProduceAsync(1).WaitAsync(Timeout);

        connected.Task.IsCompleted.ShouldBeTrue();
        harness.Published.ToArray().ShouldBe([1]);
        releaseDisconnection.SetResult();
        await disconnecting.WaitAsync(Timeout);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        void CompleteAttemptAndDisconnect()
        {
            harness.ReleaseConnection();
            connected.Task.Wait(Timeout).ShouldBeTrue();
            disconnecting = harness.Client.DisconnectAsync().AsTask();
        }
    }

    // Nothing was connected before that must not be connected again. The broker can also accept the connection only to reject the client.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The calls complete before the disposal")]
    public async Task DisconnectAsync_ShouldLetHandlerPublish_WhenClientConnectsForTheFirstTimeMeanwhile(bool isRejected)
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        TaskCompletionSource<Task> publishingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            Task publishing = harness.ProduceAsync(1);
            publishingSource.TrySetResult(publishing);
            await publishing.WaitAsync(Timeout);
        });

        if (isRejected)
            harness.RejectConnection();
        else
            harness.LoseConnection();

        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await harness.TimeProvider.WaitForStartedTimersAsync(1);
        harness.ConnectionAttempts.ShouldBe(1);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        Task handlerPublishing = await publishingSource.Task.WaitAsync(Timeout);
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await handlerPublishing.WaitAsync(Timeout);
        await disconnecting.WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([1]);
        harness.ConnectionAttempts.ShouldBe(2);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    // A subscriber could otherwise believe to have published, or wait for the reconnection that waits for it
    [Fact]
    public async Task CloseBrokenConnection_ShouldFailPublishUntilConnected_WhenSessionIsCurrent()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        harness.HoldDisconnection();

        harness.Client.CloseBrokenConnection(1);

        ProduceException exception = await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));
        exception.InnerException.ShouldBeOfType<ProduceException>().Message
            .ShouldBe("Cannot publish because an acknowledgment failed and the MQTT client is closing the connection.");
        harness.Client.IsConnected.ShouldBeTrue();

        // Nothing is being processed anymore: the message waits for the new connection
        harness.ReleaseDisconnection();
        await WaitUntilAsync(() => !harness.Client.IsConnected);
        harness.HoldNextConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        // A message published while the lost connection is still being handled would fail
        await WaitUntilAsync(() => harness.ConnectionAttempts >= 2);
        Task publishing = harness.ProduceAsync(2);
        publishing.IsCompleted.ShouldBeFalse();
        harness.ReleaseConnection();
        await publishing.WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([2]);

        // The failure of the previous connection is reported again, before and after the one of the current connection
        harness.Client.CloseBrokenConnection(1);
        await harness.ProduceAsync(3).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([2, 3]);

        harness.HoldDisconnection();
        harness.Client.CloseBrokenConnection(2);
        harness.Client.CloseBrokenConnection(1);
        await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(4).WaitAsync(Timeout));
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The handler completes before the harness is disposed")]
    public async Task ConnectionLost_ShouldNotConnect_WhenDisconnectIsRequestedWhileHandlingIt()
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Task> disconnectingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task.WaitAsync(Timeout));
        harness.Client.ConnectionLost.AddHandler(_ =>
        {
            disconnectingSource.SetResult(harness.Client.DisconnectAsync().AsTask());

            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();
        harness.LoseConnection();
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        Task disconnecting = await disconnectingSource.Task.WaitAsync(Timeout);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.WaitForStartedTimersAsync(3);

        harness.ConnectionAttempts.ShouldBe(1);
        releaseDisconnection.SetResult();
        await disconnecting.WaitAsync(Timeout);
        await WaitUntilAsync(() => harness.Client.Status == ClientStatus.Disconnected);
        harness.ConnectionAttempts.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectionLost_ShouldProvideNumberOfEndedSession()
    {
        await using SubscriberHarness harness = new();
        ConcurrentQueue<string> events = new();
        harness.Client.SessionOpening.AddHandler(sessionNumber =>
        {
            events.Enqueue($"Opening {sessionNumber}");

            return ValueTask.CompletedTask;
        });

        harness.Client.ConnectionLost.AddHandler(sessionNumber =>
        {
            events.Enqueue($"Lost {sessionNumber}");

            return ValueTask.CompletedTask;
        });

        await harness.ConnectAsync();

        // The first attempt to connect again fails
        harness.ReportNotConnectedOnce = true;
        harness.DropConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await WaitUntilAsync(() => harness.Client.IsConnected);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => harness.Client.IsConnected);

        events.ToArray().ShouldBe(["Opening 1", "Lost 1", "Opening 2", "Lost 2", "Opening 3", "Opening 4"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Modified for the following disconnection to succeed")]
    public async Task ConnectionLost_ShouldNotPreventDisconnection_WhenDisconnectingCallbackFails(bool isReconnecting)
    {
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);
        bool isFailing = true;
        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientDisconnectingCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(_ => isFailing
                ? ValueTask.FromException(new InvalidOperationException("The callback failed."))
                : ValueTask.CompletedTask);
        await harness.ConnectAsync();
        harness.DropConnection();

        if (isReconnecting)
        {
            // The clock of the retry delay is frozen
            await harness.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(() => harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout));
            harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
            harness.ConnectionAttempts.ShouldBe(1);
            await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        }

        await WaitUntilAsync(() => harness.Client.IsConnected);
        harness.ConnectionAttempts.ShouldBe(2);
        harness.Logger.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            eventId: IntegrationLogEvents.BrokerClientDisconnectError.EventId.Id,
            exceptionMessage: "The callback failed.");
        isFailing = false;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionLost_ShouldNotifyOncePerConnection_DespiteFailedReconnectAttempts(bool isRejected)
    {
        SilverbackLoggerSubstitute<MqttClientWrapper> logger = new();
        await using ProducerHarness harness = new(logger: logger);
        int notifications = 0;
        harness.Client.Disconnected.AddHandler(_ =>
        {
            Interlocked.Increment(ref notifications);

            return ValueTask.CompletedTask;
        });
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        for (int loss = 1; loss <= 2; loss++)
        {
            int previousAttempts = harness.ConnectionAttempts;
            harness.LoseConnection();

            if (isRejected)
                harness.RejectConnection();

            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
            await WaitUntilAsync(() => harness.ConnectionAttempts == previousAttempts + 2);
            notifications.ShouldBe(loss);

            harness.RestoreConnection();
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
            await harness.ProduceAsync((byte)loss).WaitAsync(Timeout);
            notifications.ShouldBe(loss);

            // The connection loop, which checks the connection three times for each loss, logs before it waits again
            await harness.TimeProvider.WaitForStartedTimersAsync((3 * loss) + 1);

            // Only the first failure after each loss is a warning
            logger.Received(
                LogLevel.Warning,
                isRejected ? typeof(MqttConnectException) : typeof(InvalidOperationException),
                eventId: MqttLogEvents.ConnectError.EventId.Id,
                expectedCount: loss);
            logger.Received(LogLevel.Warning, null, eventId: MqttLogEvents.ConnectionLost.EventId.Id, expectedCount: loss);
            logger.Received(LogLevel.Information, null, eventId: MqttLogEvents.Reconnected.EventId.Id, expectedCount: loss);
        }

        harness.Published.ToArray().ShouldBe([1, 2]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback completes before the harness is disposed")]
    public async Task ProduceAsync_ShouldWaitForConnection_WhenBrokerRejectsFirstAttempts()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        harness.RejectConnection();
        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await harness.TimeProvider.WaitForStartedTimersAsync(1);
        Task publishing = harness.ProduceAsync(1);

        // A rejected attempt taken for a lost connection would be handled until the publish fails
        harness.Client.Disconnected.AddHandler(async _ =>
            await publishing.WaitAsync(Timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing));

        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.WaitForStartedTimersAsync(2);
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await publishing.WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([1]);
        harness.ConnectionAttempts.ShouldBe(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectAsync_ShouldNotReportConnectionLost_WhenClientWasNeverConnected(bool isRejected)
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource releaseDisconnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnecting.AddHandler(async _ => await releaseDisconnection.Task.WaitAsync(Timeout));
        int notifications = 0;
        harness.Client.Disconnected.AddHandler(_ =>
        {
            Interlocked.Increment(ref notifications);

            return ValueTask.CompletedTask;
        });

        if (isRejected)
            harness.RejectConnection();
        else
            harness.LoseConnection();

        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        Task disconnecting = harness.Client.DisconnectAsync().AsTask();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.WaitForStartedTimersAsync(3);
        notifications.ShouldBe(0);
        releaseDisconnection.SetResult();
        await disconnecting.WaitAsync(Timeout);

        // Raised only by the requested disconnection
        notifications.ShouldBe(1);
        harness.Logger.DidNotReceive(LogLevel.Warning, null, eventId: MqttLogEvents.ConnectionLost.EventId.Id);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The hook runs, and is awaited, before the disposal")]
    public async Task ConnectionLost_ShouldNotNotifyAgain_WhenClientIsDisconnectedBeforeConnectionLossIsNotified()
    {
        HookLogger logger = new();
        await using ProducerHarness harness = new(logger: logger);
        int notifications = 0;
        harness.Client.Disconnected.AddHandler(_ =>
        {
            Interlocked.Increment(ref notifications);

            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();
        Task disconnecting = Task.CompletedTask;
        using ManualResetEventSlim loopCanceled = new();
        harness.Client.ConnectionClosing.AddHandler(_ =>
        {
            loopCanceled.Set();

            return ValueTask.CompletedTask;
        });

        // The client is being disconnected by the time the connection loop, which detected the lost connection, would notify it
        logger.OnLog(
            MqttLogEvents.ConnectionLost,
            () =>
            {
                disconnecting = harness.Client.DisconnectAsync().AsTask();
                loopCanceled.Wait(Timeout);
            });
        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await WaitUntilAsync(() => loopCanceled.IsSet);
        await disconnecting.WaitAsync(Timeout);
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        // Give the connection loop the time to notify the lost connection, if it doesn't check the cancellation first
        await Task.Delay(200);
        notifications.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectionLost_ShouldRetryCleanup_WhenItFails()
    {
        await using ProducerHarness harness = new();
        int notifications = 0;
        TaskCompletionSource<bool> cleanedUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.ConnectionLost.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref notifications) == 1)
                throw new InvalidOperationException("Cleanup failed.");

            cleanedUp.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        await harness.ConnectAsync();
        harness.LoseConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        await cleanedUp.Task.WaitAsync(Timeout);
        notifications.ShouldBe(2);

        // Wait until the wrapper has returned from the cleanup callback before publishing again
        await WaitUntilAsync(() => harness.ConnectionAttempts >= 2);
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        harness.ReleasePublish.TrySetResult(true);
        await harness.ProduceAsync(1).WaitAsync(Timeout);
        notifications.ShouldBe(2);
    }

    // The client can be connected again in the meantime
    [Fact]
    public async Task ConnectionLost_ShouldLeaveClientDisconnected_WhenDisconnectedHandlerDisconnectsIt()
    {
        await using ProducerHarness harness = new();
        TaskCompletionSource<ClientStatus> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Client.Disconnected.AddHandler(async client =>
        {
            if (client.Status != ClientStatus.Initialized)
                return;

            await client.DisconnectAsync();
            disconnected.TrySetResult(client.Status);
        });
        await harness.ConnectAsync();
        harness.LoseConnection();
        harness.RestoreConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        // The handler isn't called by a transition of the client and can wait for the disconnection
        (await disconnected.Task.WaitAsync(Timeout)).ShouldBe(ClientStatus.Disconnected);
        int attemptsCount = harness.ConnectionAttempts;

        // Gives the connection loop the time to connect again, if it still did
        harness.TimeProvider.Advance(ConnectionMonitorInterval);
        await Task.Delay(50);

        harness.ConnectionAttempts.ShouldBe(attemptsCount);
        harness.Client.IsConnected.ShouldBeFalse();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        await harness.ConnectAsync();
        harness.Client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task DisconnectAsync_ShouldNotLogConnectError_WhenConnectionAttemptIsCanceled()
    {
        await using ProducerHarness harness = new();
        harness.BlockConnection();
        await harness.Client.ConnectAsync();
        await harness.ConnectionStarted.Task.WaitAsync(Timeout);

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        await harness.ConnectionCanceled.Task.WaitAsync(Timeout);

        // Give the connection loop the time to handle the canceled attempt
        await Task.Delay(100);

        harness.Logger.DidNotReceive(
            LogLevel.Warning,
            typeof(OperationCanceledException),
            eventId: MqttLogEvents.ConnectError.EventId.Id);
        harness.Logger.DidNotReceive(
            LogLevel.Debug,
            typeof(OperationCanceledException),
            eventId: MqttLogEvents.ConnectRetryError.EventId.Id);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnectNativeClient_WhenConnectionAttemptCompletesAfterCancellation()
    {
        await using SubscriberHarness harness = new();
        harness.BlockNextConnection();
        await harness.Client.ConnectAsync();
        await harness.ConnectionStarted.Task.WaitAsync(Timeout);

        Task disconnectTask = harness.Client.DisconnectAsync().AsTask();

        // Give the disconnect the time to complete, if it doesn't wait for the connection attempt
        await Task.WhenAny(disconnectTask, Task.Delay(100));
        harness.ReleaseConnection();
        await disconnectTask.WaitAsync(Timeout);

        harness.NativeCalls.ShouldContain("Disconnect");
        harness.Client.IsConnected.ShouldBeFalse();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        await harness.ConnectAsync();

        harness.Client.IsConnected.ShouldBeTrue();
        CountSubscribeCalls(harness).ShouldBe(1);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldDisconnectNativeClient_WhenReconnectionAttemptCompletesAfterCancellation()
    {
        await using SubscriberHarness harness = new();
        await harness.ConnectAsync();
        harness.BlockNextConnection();
        harness.DropConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.ConnectionStarted.Task.WaitAsync(Timeout);

        Task disconnectTask = harness.Client.DisconnectAsync().AsTask();

        // Give the disconnect the time to complete, if it doesn't wait for the reconnection attempt
        await Task.WhenAny(disconnectTask, Task.Delay(100));
        harness.ReleaseConnection();
        await disconnectTask.WaitAsync(Timeout);

        harness.NativeCalls.ShouldContain("Disconnect");
        harness.Client.IsConnected.ShouldBeFalse();
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);

        await harness.Client.ConnectAsync();
        await WaitUntilAsync(() => CountSubscribeCalls(harness) == 2);

        harness.Client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task ConnectAsync_ShouldLogErrorAndRetry_WhenClientIsNotConnectedAfterConnecting()
    {
        await using SubscriberHarness harness = new();
        harness.ReportNotConnectedOnce = true;

        Task connecting = harness.ConnectAsync();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await connecting;

        harness.Client.IsConnected.ShouldBeTrue();
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(MqttConnectException),
            eventId: MqttLogEvents.ConnectError.EventId.Id,
            exceptionMessage: "The call to ConnectAsync returned but the client is not connected.");
    }

    [Fact]
    public async Task ConnectAsync_ShouldLogErrorAndRetry_WhenConnectionAttemptTimesOut()
    {
        await using ProducerHarness harness = new(TimeSpan.FromMilliseconds(100));
        harness.BlockConnection();
        Task connecting = harness.ConnectAsync();

        await harness.ConnectionCanceled.Task.WaitAsync(Timeout);
        harness.UnblockConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await connecting;

        harness.Client.IsConnected.ShouldBeTrue();
        harness.ConnectionAttempts.ShouldBe(2);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(OperationCanceledException),
            eventId: MqttLogEvents.ConnectError.EventId.Id);
    }

    [Fact]
    public async Task ConnectAsync_ShouldLogConnectError_WhenSubscribeFails()
    {
        await using SubscriberHarness harness = new();
        harness.BlockSubscribe = true;
        await harness.Client.ConnectAsync();
        await harness.SubscribeStarted.Task.WaitAsync(Timeout);
        harness.BlockSubscribe = false;

        harness.FailPendingSubscribe(new InvalidOperationException("Subscribe failed."));

        // The failure is logged before the subscription is retried
        Task connecting = harness.ConnectAsync();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await connecting;

        harness.Logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            eventId: MqttLogEvents.ConnectError.EventId.Id,
            exceptionMessage: "Subscribe failed.");
    }

    [Theory]
    [InlineData("connected handler")]
    [InlineData("subscribe")]
    [InlineData("subscribed handler")]
    public async Task ConnectAsync_ShouldRetryOnlyFailedStep_WhenSetupFailsWhileConnected(string failure)
    {
        const int failures = 3;
        await using SubscriberHarness harness = new();
        int connectedCount = 0;
        int subscribedCount = 0;
        int disconnectedCount = 0;
        int expectedConnectedCount = failure == "connected handler" ? failures + 1 : 1;
        int expectedSubscribeCount = failure == "subscribe" ? failures + 1 : 1;
        int expectedSubscribedCount = failure == "subscribed handler" ? failures + 1 : 1;
        TaskCompletionSource<bool> setupCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (failure == "subscribe")
            harness.SubscribeFailures = failures;

        harness.Client.Connected.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref connectedCount) <= failures && failure == "connected handler")
                throw new InvalidOperationException("Connected handler failed.");

            return ValueTask.CompletedTask;
        });

        harness.Client.Subscribed.AddHandler(_ =>
        {
            if (Interlocked.Increment(ref subscribedCount) <= failures && failure == "subscribed handler")
                throw new InvalidOperationException("Subscribed handler failed.");

            setupCompleted.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        harness.Client.Disconnected.AddHandler(_ =>
        {
            Interlocked.Increment(ref disconnectedCount);

            return ValueTask.CompletedTask;
        });

        await harness.Client.ConnectAsync();

        for (int i = 0; i < failures; i++)
        {
            setupCompleted.Task.IsCompleted.ShouldBeFalse();
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        }

        await setupCompleted.Task.WaitAsync(Timeout);

        // Let the connection loop run twice more, which doesn't run any step again
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        connectedCount.ShouldBe(expectedConnectedCount);
        harness.NativeCalls.ToArray().ShouldBe(Enumerable.Repeat("Subscribe", expectedSubscribeCount));
        subscribedCount.ShouldBe(expectedSubscribedCount);
        harness.ConnectionAttempts.ShouldBe(1);
        disconnectedCount.ShouldBe(0);

        Type exceptionType = failure == "subscribe" ? typeof(MqttCommunicationTimedOutException) : typeof(InvalidOperationException);
        harness.Logger.Received(LogLevel.Warning, exceptionType, eventId: MqttLogEvents.ConnectError.EventId.Id);
        harness.Logger.Received(LogLevel.Debug, exceptionType, eventId: MqttLogEvents.ConnectRetryError.EventId.Id);
    }

    [Fact]
    public async Task DisconnectAsync_ShouldStopRetryingSetup()
    {
        await using SubscriberHarness harness = new();
        int connectedCount = 0;
        TaskCompletionSource disconnectingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseDisconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.SubscribeFailures = int.MaxValue;

        harness.Client.Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref connectedCount);

            return ValueTask.CompletedTask;
        });

        harness.Client.Disconnecting.AddHandler(async _ =>
        {
            disconnectingStarted.TrySetResult();
            await releaseDisconnecting.Task;
        });

        Task disconnectTask;
        int subscribeCount;

        try
        {
            await harness.Client.ConnectAsync();
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
            await WaitUntilAsync(() => CountSubscribeCalls(harness) == 2);
            disconnectTask = harness.Client.DisconnectAsync().AsTask();
            await disconnectingStarted.Task.WaitAsync(Timeout);

            // The connection loop keeps running until the client is disconnected, without retrying
            subscribeCount = CountSubscribeCalls(harness);
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

            CountSubscribeCalls(harness).ShouldBe(subscribeCount);
        }
        finally
        {
            // Released also when the test fails, not to block the disposal
            releaseDisconnecting.TrySetResult();
        }

        await disconnectTask.WaitAsync(Timeout);

        // Give the connection loop the time to retry, if it still did
        harness.TimeProvider.Advance(ConnectionMonitorInterval);
        await Task.Delay(100);

        CountSubscribeCalls(harness).ShouldBe(subscribeCount);

        harness.SubscribeFailures = 0;
        await harness.ConnectAsync();

        CountSubscribeCalls(harness).ShouldBe(subscribeCount + 1);
        connectedCount.ShouldBe(2);
    }

    [Fact]
    public async Task ConnectionLost_ShouldRunWholeSetupAgain_WhenSetupStepFailed()
    {
        await using SubscriberHarness harness = new();
        int connectedCount = 0;
        TaskCompletionSource<bool> subscribedFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> subscribedAfterReconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Client.Connected.AddHandler(_ =>
        {
            Interlocked.Increment(ref connectedCount);

            return ValueTask.CompletedTask;
        });

        // Fails until the connection is lost
        harness.Client.Subscribed.AddHandler(_ =>
        {
            if (connectedCount == 1)
            {
                subscribedFailed.TrySetResult(true);
                throw new InvalidOperationException("Subscribed handler failed.");
            }

            subscribedAfterReconnect.TrySetResult(true);

            return ValueTask.CompletedTask;
        });

        await harness.Client.ConnectAsync();
        await subscribedFailed.Task.WaitAsync(Timeout);
        harness.DropConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await subscribedAfterReconnect.Task.WaitAsync(Timeout);

        connectedCount.ShouldBe(2);
        CountSubscribeCalls(harness).ShouldBe(2);
        harness.ConnectionAttempts.ShouldBe(2);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task ConnectAsync_ShouldLogAndStayConnected_WhenConnectedCallbackFails()
    {
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        TaskCompletionSource<bool> callbackInvoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbackCount = 0;
        int subscribedCount = 0;
        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientConnectedCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref callbackCount);
                callbackInvoked.TrySetResult(true);
                throw new InvalidOperationException("Callback failed.");
            });

        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);

        harness.Client.Subscribed.AddHandler(_ =>
        {
            Interlocked.Increment(ref subscribedCount);

            return ValueTask.CompletedTask;
        });

        await harness.ConnectAsync();
        await callbackInvoked.Task.WaitAsync(Timeout);

        // Let the connection loop run twice more, which doesn't retry the setup
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);

        callbackCount.ShouldBe(1);
        subscribedCount.ShouldBe(1);
        harness.NativeCalls.ToArray().ShouldBe(["Subscribe"]);
        harness.ConnectionAttempts.ShouldBe(1);
        harness.Logger.Received(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            eventId: MqttLogEvents.ConnectError.EventId.Id,
            exceptionMessage: "Callback failed.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task ConnectionLost_ShouldReconnectAndInvokeConnectedCallbacksInOrder_WhenPreviousOnesAreRunning(bool isDisconnected)
    {
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        TaskCompletionSource firstCallbackInvoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondCallbackInvoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseFirstCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbackCount = 0;
        int subscribedCount = 0;
        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientConnectedCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref callbackCount) > 1)
                {
                    secondCallbackInvoked.TrySetResult();
                    return ValueTask.CompletedTask;
                }

                firstCallbackInvoked.TrySetResult();
                return new ValueTask(releaseFirstCallback.Task);
            });
        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);
        harness.Client.Subscribed.AddHandler(_ =>
        {
            Interlocked.Increment(ref subscribedCount);

            return ValueTask.CompletedTask;
        });

        await harness.ConnectAsync();
        await firstCallbackInvoked.Task.WaitAsync(Timeout);
        harness.DropConnection();
        await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval).WaitAsync(Timeout);
        await WaitUntilAsync(() => subscribedCount == 2);

        harness.ConnectionAttempts.ShouldBe(2);
        callbackCount.ShouldBe(1);

        if (isDisconnected)
            await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        releaseFirstCallback.SetResult();

        if (isDisconnected)
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        else
            await secondCallbackInvoked.Task.WaitAsync(Timeout);

        callbackCount.ShouldBe(isDisconnected ? 1 : 2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldConnectAgain_WhenInitializedAndDisconnectingHandlersFailed()
    {
        await using ProducerHarness harness = new();
        int initializedCount = 0;
        int subscribedCount = 0;
        harness.Client.Subscribed.AddHandler(_ =>
        {
            Interlocked.Increment(ref subscribedCount);

            return ValueTask.CompletedTask;
        });
        harness.Client.Initialized.AddHandler(async _ =>
        {
            if (Interlocked.Increment(ref initializedCount) > 1)
                return;

            await WaitUntilAsync(() => subscribedCount == 1);

            throw new InvalidOperationException("Initialized handler failed.");
        });
        harness.Client.Disconnecting.AddHandler(_ => throw new NotSupportedException("Disconnecting handler failed."));

        await Should.ThrowAsync<Exception>(() => harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout));
        harness.Client.Status.ShouldBe(ClientStatus.Disconnected);
        harness.Client.IsConnected.ShouldBeFalse();

        await harness.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => subscribedCount == 2);

        harness.ConnectionAttempts.ShouldBe(2);
        harness.Client.Status.ShouldBe(ClientStatus.Initialized);

        harness.ReleasePublish.TrySetResult(true);
        await harness.ProduceAsync(1).WaitAsync(Timeout);
        harness.Published.ToArray().ShouldBe([1]);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Invoked by the disconnection, before the harness is disposed")]
    public async Task DisconnectAsync_ShouldNotLogConnectError_WhenSubscribeFailsWhileDisconnecting()
    {
        await using SubscriberHarness harness = new();
        harness.BlockSubscribe = true;

        // Like MQTTnet, which fails the pending requests when it's disconnected
        harness.OnDisconnecting = () => harness.FailPendingSubscribe(new InvalidOperationException("Subscribe failed."));
        await harness.Client.ConnectAsync();
        await harness.SubscribeStarted.Task.WaitAsync(Timeout);

        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Logger.DidNotReceive(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            eventId: MqttLogEvents.ConnectError.EventId.Id);
    }

    [Fact]
    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public async Task DisconnectAsync_ShouldNotLogConnectError_WhenConnectedCallbackFailsWhileDisconnecting()
    {
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        TaskCompletionSource<bool> callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Without RunContinuationsAsynchronously: once the wrapper awaits the callback, it handles the failure before SetException returns
        TaskCompletionSource pendingCallback = new();

        callbacksInvoker
            .InvokeAsync(Arg.Any<Func<IMqttClientConnectedCallback, Task>>(), Arg.Any<IServiceProvider?>(), Arg.Any<bool>())
            .Returns(_ =>
            {
                callbackStarted.TrySetResult(true);

                return new ValueTask(pendingCallback.Task);
            });

        await using SubscriberHarness harness = new(callbacksInvoker: callbacksInvoker);
        await harness.Client.ConnectAsync();
        await callbackStarted.Task.WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        pendingCallback.SetException(new InvalidOperationException("Callback failed."));

        // Give the connection loop the time to handle the failure, if it wasn't awaiting the callback yet
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        harness.Logger.DidNotReceive(
            LogLevel.Warning,
            typeof(InvalidOperationException),
            eventId: MqttLogEvents.ConnectError.EventId.Id);
    }

    [Fact]
    public async Task ConnectAsync_ShouldReportRealClientConnectedOnlyAfterConnectionCheckDelay()
    {
        await using LoopbackMqttBroker broker = new();
        using IMqttClient nativeClient = new MqttClientFactory().CreateMqttClient();
        IBrokerClientCallbacksInvoker callbacksInvoker = Substitute.For<IBrokerClientCallbacksInvoker>();
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("127.0.0.1", broker.Port)
            .WithClientId("test-client")
            .Produce<string>(endpoint => endpoint.ProduceTo("output"))
            .Build();
        await using MqttClientWrapper client = new(
            "client1",
            nativeClient,
            configuration,
            callbacksInvoker,
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
        TaskCompletionSource<bool> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connected.AddHandler(_ =>
        {
            connected.TrySetResult(true);

            return ValueTask.CompletedTask;
        });
        Stopwatch stopwatch = Stopwatch.StartNew();

        await client.ConnectAsync();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The wrapper checks the connection of the real client again 5 seconds after connecting (with a margin for the timer
        // resolution)
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(4.5));
        client.IsConnected.ShouldBeTrue();
    }

    [Fact]
    public async Task UnsubscribeAsync_ShouldNotCallBroker_WhenNoTopicFilterIsSubscribed()
    {
        await using SubscriberHarness harness = new();
        harness.SubscribeResultCodes["$share/group/topic1"] = MqttClientSubscribeResultCode.NotAuthorized;
        harness.SubscribeResultCodes["topic2"] = MqttClientSubscribeResultCode.NotAuthorized;
        await harness.Client.ConnectAsync();
        await WaitUntilAsync(() => harness.Client.SubscribedTopicsFilters.Count == 0);

        await harness.Client.UnsubscribeAsync().WaitAsync(Timeout);

        harness.NativeCalls.ToArray().ShouldBe(["Subscribe"]);
    }

    [Fact]
    public async Task Produce_ShouldPublishEmptyPayload_WhenContentIsNull()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        await harness.ProduceAsync(null, null).WaitAsync(Timeout);

        harness.PublishedMessages.Single().Payload.IsEmpty.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, new[] { "custom=value" })]
    [InlineData(10, new[] { "custom=value", "x-chunk-message-id=key1" })]
    [InlineData(int.MaxValue, new[] { "custom=value" })] // The default chunk size, meaning that the messages aren't chunked
    public async Task Produce_ShouldMapHeadersToMqtt5Properties(int? chunkSize, string[] expectedUserProperties)
    {
        await using ProducerHarness harness = new(configureEndpoint: endpoint =>
        {
            if (chunkSize != null)
                endpoint.EnableChunking(chunkSize.Value);
        });
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        await harness.ProduceAsync(
            [1],
            [
                new MessageHeader(MqttMessageHeaders.ResponseTopic, "reply-topic"),
                new MessageHeader(MqttMessageHeaders.CorrelationData, Convert.ToBase64String([4, 2])),
                new MessageHeader(DefaultMessageHeaders.MessageKey, "key1"),
                new MessageHeader("custom", "value")
            ]).WaitAsync(Timeout);

        MqttApplicationMessage message = harness.PublishedMessages.Single();
        message.ResponseTopic.ShouldBe("reply-topic");
        message.CorrelationData.ShouldBe([4, 2]);
        message.UserProperties.Select(property => $"{property.Name}={property.ReadValueAsString()}").ShouldBe(expectedUserProperties);
    }

    [Fact]
    public async Task Produce_ShouldSucceed_WhenNoMatchingSubscribersAndIgnoreIsConfigured()
    {
        await using ProducerHarness harness = new(configureEndpoint: endpoint => endpoint.IgnoreNoMatchingSubscribers());
        harness.PublishResult = new MqttClientPublishResult(0, MqttClientPublishReasonCode.NoMatchingSubscribers, null, []);
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        await harness.ProduceAsync(1).WaitAsync(Timeout);

        harness.Logger.DidNotReceive(LogLevel.Warning, null, eventId: MqttLogEvents.NoMatchingSubscribers.EventId.Id);
    }

    [Fact]
    public async Task Produce_ShouldLogWarning_WhenNoMatchingSubscribersAndLogWarningIsConfigured()
    {
        await using ProducerHarness harness = new(configureEndpoint: endpoint => endpoint.LogNoMatchingSubscribersWarning());
        harness.PublishResult = new MqttClientPublishResult(0, MqttClientPublishReasonCode.NoMatchingSubscribers, null, []);
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        await harness.ProduceAsync(1).WaitAsync(Timeout);

        harness.Logger.Received(
            LogLevel.Warning,
            null,
            "No matching subscribers found for the produced message | Topic: output",
            MqttLogEvents.NoMatchingSubscribers.EventId.Id);
    }

    [Fact]
    public async Task Produce_ShouldThrow_WhenNoMatchingSubscribersAndThrowIsConfigured()
    {
        await using ProducerHarness harness = new(configureEndpoint: endpoint => endpoint.ThrowNoMatchingSubscribersError());
        harness.PublishResult = new MqttClientPublishResult(0, MqttClientPublishReasonCode.NoMatchingSubscribers, null, []);
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        ProduceException exception = await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));

        MqttProduceException innerException = exception.InnerException.ShouldBeOfType<MqttProduceException>();
        innerException.Message.ShouldBe("No matching subscribers found for the message produced to output.");
        innerException.Result.ShouldBeSameAs(harness.PublishResult);
    }

    [Fact]
    public async Task Produce_ShouldThrow_WhenBrokerRejectsMessage()
    {
        await using ProducerHarness harness = new();
        harness.PublishResult = new MqttClientPublishResult(0, MqttClientPublishReasonCode.NotAuthorized, "Not allowed", []);
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        ProduceException exception = await Should.ThrowAsync<ProduceException>(() => harness.ProduceAsync(1).WaitAsync(Timeout));

        MqttProduceException innerException = exception.InnerException.ShouldBeOfType<MqttProduceException>();
        innerException.Message.ShouldBe(
            "Error occurred producing the message to the MQTT broker (NotAuthorized: 'Not allowed'). See the Result property for details.");
        innerException.Result.ShouldBeSameAs(harness.PublishResult);
    }

    [Fact]
    public async Task Produce_ShouldKeepPublishing_WhenErrorCallbackThrows()
    {
        await using ProducerHarness harness = new();
        harness.FailFirstPublish = true;
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();

        harness.Produce(
            1,
            _ => throw new InvalidOperationException("Unexpected success."),
            _ => throw new InvalidOperationException("Error callback failed."));
        await harness.ProduceAsync(2).WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Published.ToArray().ShouldBe([2]);
        harness.Logger.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred invoking the produce callback | ClientName: shutdown-test, ClientId: shutdown-test",
            4032,
            "Error callback failed.");
    }

    [Fact]
    public async Task Produce_ShouldKeepPublishingWithoutReportingError_WhenSuccessCallbackThrows()
    {
        await using ProducerHarness harness = new();
        harness.ReleasePublish.TrySetResult(true);
        await harness.ConnectAsync();
        int errorCallbacks = 0;

        harness.Produce(
            1,
            _ => throw new InvalidOperationException("Success callback failed."),
            _ => Interlocked.Increment(ref errorCallbacks));
        await harness.ProduceAsync(2).WaitAsync(Timeout);
        await harness.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);

        harness.Published.ToArray().ShouldBe([1, 2]);
        errorCallbacks.ShouldBe(0);
        harness.Logger.Received(
            LogLevel.Error,
            typeof(InvalidOperationException),
            "Error occurred invoking the produce callback | ClientName: shutdown-test, ClientId: shutdown-test",
            4032,
            "Success callback failed.");
    }

    private static int CountSubscribeCalls(SubscriberHarness harness) => harness.NativeCalls.Count(call => call == "Subscribe");

    private static bool IsCallerContextVisible(Guid objectTypeId) =>
        Activity.Current != null || new SilverbackContext(Substitute.For<IServiceProvider>()).TryGetObject(objectTypeId, out _);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource cancellation = new(Timeout);

        while (!condition())
        {
            await Task.Delay(10, cancellation.Token);
        }
    }

    // The setter of the result code isn't public
    private static MqttClientConnectResult CreateConnectResult(MqttClientConnectResultCode resultCode)
    {
        MqttClientConnectResult result = new();
        typeof(MqttClientConnectResult).GetProperty(nameof(MqttClientConnectResult.ResultCode)).ShouldNotBeNull().SetValue(result, resultCode);

        return result;
    }

    // Returns once the client is connecting, for the first time or after its connection was lost. The attempt completes only when released.
    private static async Task StartConnectionAttemptAsync(ProducerHarness harness, bool isConnectionLost)
    {
        if (isConnectionLost)
        {
            await harness.ConnectAsync();
            harness.HoldNextConnection();
            harness.LoseConnection();
            harness.RestoreConnection();
            await harness.TimeProvider.ElapseNextTimerAsync(ConnectionMonitorInterval);
        }
        else
        {
            harness.HoldNextConnection();
            await harness.Client.ConnectAsync();
        }

        await harness.ConnectionStarted.Task.WaitAsync(Timeout);
    }

    private sealed class SubscriberHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Without RunContinuationsAsynchronously: once the wrapper awaits the subscription, it handles its outcome before
        // FailPendingSubscribe returns
        private readonly TaskCompletionSource<MqttClientSubscribeResult> _pendingSubscribe = new();

        private readonly TaskCompletionSource _connectionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly Func<Task> _raiseConnectingAsync;

        private bool _isConnected;

        private bool _connectionUnavailable;

        private int _connectionAttempts;

        private bool _blockNextConnection;

        public SubscriberHarness(
            Func<MqttClientConfiguration, MqttClientConfiguration>? configure = null,
            Func<MqttClientConfigurationBuilder, MqttClientConfigurationBuilder>? configureBuilder = null,
            TimeSpan? timeout = null,
            string[]? topics = null,
            IBrokerClientCallbacksInvoker? callbacksInvoker = null)
        {
            _nativeClient.IsConnected.Returns(_ => _isConnected);

            _raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(_ => ConnectNativeClientAsync());

            _nativeClient.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                NativeCalls.Enqueue("Subscribe");

                if (SubscribeFailures > 0)
                {
                    SubscribeFailures--;
                    return Task.FromException<MqttClientSubscribeResult>(new MqttCommunicationTimedOutException());
                }

                if (BlockSubscribe)
                {
                    SubscribeStarted.TrySetResult(true);
                    return _pendingSubscribe.Task;
                }

                return Task.FromResult(
                    new MqttClientSubscribeResult(
                        0,
                        [
                            .. call.Arg<MqttClientSubscribeOptions>().TopicFilters.Select(filter =>
                                new MqttClientSubscribeResultItem(
                                    filter,
                                    SubscribeResultCodes.GetValueOrDefault(filter.Topic, MqttClientSubscribeResultCode.GrantedQoS1)))
                        ],
                        "",
                        []));
            });

            _nativeClient.UnsubscribeAsync(Arg.Any<MqttClientUnsubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                NativeCalls.Enqueue("Unsubscribe");
                UnsubscribedTopicFilters = call.Arg<MqttClientUnsubscribeOptions>().TopicFilters;

                if (UnsubscribeException != null)
                    throw UnsubscribeException;

                // Like MQTTnet, which fails the pending request when the token is canceled
                if (HangUnsubscribe)
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, call.Arg<CancellationToken>())
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    throw new MqttCommunicationTimedOutException();
                }

                return new MqttClientUnsubscribeResult(
                    0,
                    [
                        .. UnsubscribedTopicFilters.Select(filter =>
                            new MqttClientUnsubscribeResultItem(
                                filter,
                                UnsubscribeResultCodes.GetValueOrDefault(filter, MqttClientUnsubscribeResultCode.Success)))
                    ],
                    "",
                    []);
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                NativeCalls.Enqueue("Disconnect");
                OnDisconnecting?.Invoke();

                if (DisconnectException != null)
                    throw DisconnectException;

                _isConnected = false;

                return Task.CompletedTask;
            });

            MqttClientConfigurationBuilder builder = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("test-broker")
                .WithClientId("test-client")
                .WithTimeout(timeout ?? TimeSpan.FromSeconds(30))
                .Consume(endpoint => endpoint.ConsumeFrom(topics ?? ["$share/group/topic1", "topic2"]));
            MqttClientConfiguration configuration = (configureBuilder?.Invoke(builder) ?? builder).Build();
            Client = new MqttClientWrapper(
                "client1",
                _nativeClient,
                configure?.Invoke(configuration) ?? configuration,
                callbacksInvoker ?? Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider,
                Logger);

            Client.Subscribed.AddHandler(_ =>
            {
                _subscribed.TrySetResult(true);

                return ValueTask.CompletedTask;
            });
        }

        public ObservableFakeTimeProvider TimeProvider { get; } = new();

        public MqttClientWrapper Client { get; }

        public SilverbackLoggerSubstitute<MqttClientWrapper> Logger { get; } = new();

        public ConcurrentQueue<string> NativeCalls { get; } = new();

        public IReadOnlyCollection<string>? UnsubscribedTopicFilters { get; private set; }

        public Dictionary<string, MqttClientSubscribeResultCode> SubscribeResultCodes { get; } = [];

        public Dictionary<string, MqttClientUnsubscribeResultCode> UnsubscribeResultCodes { get; } = [];

        public Exception? UnsubscribeException { get; set; }

        public bool HangUnsubscribe { get; set; }

        public bool BlockSubscribe { get; set; }

        // The next connection attempt returns without connecting the client
        public bool ReportNotConnectedOnce { get; set; }

        public TaskCompletionSource<bool> SubscribeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ConnectionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? DisconnectException { get; set; }

        public Action? OnDisconnecting { get; set; }

        // The number of the next subscriptions to fail, timing out
        public int SubscribeFailures { get; set; }

        public int ConnectionAttempts => _connectionAttempts;

        public async Task ConnectAsync()
        {
            await Client.ConnectAsync();
            await _subscribed.Task.WaitAsync(Timeout);
        }

        public void FailPendingSubscribe(Exception exception) => _pendingSubscribe.SetException(exception);

        // The next connection attempt completes only when released, regardless of the cancellation, like MQTTnet once it received the
        // CONNACK
        public void BlockNextConnection() => _blockNextConnection = true;

        public void ReleaseConnection() => _connectionGate.TrySetResult();

        public void LoseConnection()
        {
            _connectionUnavailable = true;
            _isConnected = false;
        }

        // The broker stays available for the reconnection
        public void DropConnection() => _isConnected = false;

        public async ValueTask DisposeAsync()
        {
            ReleaseConnection();
            await Client.DisposeAsync();
            _nativeClient.Dispose();
        }

        private async Task<MqttClientConnectResult> ConnectNativeClientAsync()
        {
            Interlocked.Increment(ref _connectionAttempts);
            await _raiseConnectingAsync();

            if (_connectionUnavailable)
                throw new InvalidOperationException("The broker is unavailable.");

            if (_blockNextConnection)
            {
                _blockNextConnection = false;
                ConnectionStarted.TrySetResult();
                await _connectionGate.Task;
            }

            if (ReportNotConnectedOnce)
            {
                ReportNotConnectedOnce = false;
                return new MqttClientConnectResult();
            }

            _isConnected = true;

            return new MqttClientConnectResult();
        }
    }

    private sealed class ProducerHarness : IAsyncDisposable
    {
        private readonly IMqttClient _nativeClient = Substitute.For<IMqttClient>();

        private readonly MqttProducerEndpoint _endpoint;

        private TaskCompletionSource<bool> _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _isConnected;

        private bool _published;

        private bool _connectionUnavailable;

        private bool _connectionRejected;

        private bool _connectionBlocked;

        private bool _reportConnectedWhileBlocked;

        private TaskCompletionSource? _connectionGate;

        private TaskCompletionSource? _disconnectionGate;

        private int _connectionAttempts;

        private Action? _onNextConnectionCheck;

        public ProducerHarness(
            TimeSpan? timeout = null,
            Action<MqttProducerEndpointConfigurationBuilder<string>>? configureEndpoint = null,
            ISilverbackLogger? logger = null,
            IBrokerClientCallbacksInvoker? callbacksInvoker = null)
        {
            _nativeClient.IsConnected.Returns(_ =>
            {
                bool isConnected = _isConnected;
                Interlocked.Exchange(ref _onNextConnectionCheck, null)?.Invoke();

                return isConnected;
            });

            Func<Task> raiseConnectingAsync = _nativeClient.CaptureConnectingEvent();
            _nativeClient.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref _connectionAttempts);
                ConnectionCancellationToken = call.Arg<CancellationToken>();
                await raiseConnectingAsync();

                if (_connectionBlocked)
                {
                    _isConnected = _reportConnectedWhileBlocked;
                    ConnectionStarted.TrySetResult(true);
                    await Task.Delay(System.Threading.Timeout.Infinite, ConnectionCancellationToken)
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    ConnectionCanceled.TrySetResult(true);
                    ConnectionCancellationToken.ThrowIfCancellationRequested();
                }

                if (_connectionGate is { Task.IsCompleted: false } connectionGate)
                {
                    ConnectionStarted.TrySetResult(true);
                    await connectionGate.Task.WaitAsync(ConnectionCancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                    if (ConnectionCancellationToken.IsCancellationRequested)
                    {
                        ConnectionAborted.TrySetResult();
                        ConnectionCancellationToken.ThrowIfCancellationRequested();
                    }
                }

                if (_connectionUnavailable)
                    throw new InvalidOperationException("The broker is unavailable.");

                if (_connectionRejected)
                    return CreateConnectResult(MqttClientConnectResultCode.ServerUnavailable);

                _isConnected = true;

                return new MqttClientConnectResult();
            });

            _nativeClient.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                PublishCancellationToken = call.Arg<CancellationToken>();
                PublishStarted.TrySetResult(true);
                await ReleasePublish.Task.WaitAsync(PublishCancellationToken);
                MqttApplicationMessage message = call.Arg<MqttApplicationMessage>();

                if (FailFirstPublish && message.Payload.ToArray() is [1])
                    throw new InvalidOperationException("Publishing failed.");

                _published = true;
                PublishedMessages.Enqueue(message);

                return PublishResult;
            });

            _nativeClient.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                if (_disconnectionGate != null)
                    await _disconnectionGate.Task.WaitAsync(Timeout);

                PublishedBeforeDisconnect = _published;
                _isConnected = false;
            });

            MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
                .ConnectViaTcp("shutdown-test-broker")
                .WithClientId("shutdown-test")
                .WithTimeout(timeout ?? TimeSpan.FromSeconds(30))
                .Produce<string>(endpoint =>
                {
                    endpoint.ProduceTo("output");
                    configureEndpoint?.Invoke(endpoint);
                })
                .Build();
            _endpoint = new MqttProducerEndpoint("output", configuration.ProducerEndpoints.Single());
            Client = new MqttClientWrapper(
                "shutdown-test",
                _nativeClient,
                configuration,
                callbacksInvoker ?? Substitute.For<IBrokerClientCallbacksInvoker>(),
                TimeProvider,
                logger ?? Logger);
            IBrokerBehaviorsProvider<IProducerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IProducerBehavior>>();
            behaviors.GetBehaviorsList().Returns([]);
            Producer = new MqttProducer(
                "shutdown-test",
                Client,
                configuration,
                behaviors,
                Substitute.For<IServiceProvider>(),
                Substitute.For<ISilverbackLogger<MqttProducer>>());

            Client.Subscribed.AddHandler(_ =>
            {
                _subscribed.TrySetResult(true);

                return ValueTask.CompletedTask;
            });
        }

        public ObservableFakeTimeProvider TimeProvider { get; } = new();

        public MqttClientWrapper Client { get; }

        public MqttProducer Producer { get; }

        public SilverbackLoggerSubstitute<MqttClientWrapper> Logger { get; } = new();

        public ConcurrentQueue<MqttApplicationMessage> PublishedMessages { get; } = new();

        public IEnumerable<byte> Published => PublishedMessages.Select(message => message.Payload.FirstSpan[0]);

        public MqttClientPublishResult PublishResult { get; set; } = new(0, MqttClientPublishReasonCode.Success, null, []);

        public TaskCompletionSource<bool> PublishStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ReleasePublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ConnectionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ConnectionCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Set when the attempt held with HoldNextConnection is canceled
        public TaskCompletionSource ConnectionAborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken PublishCancellationToken { get; private set; }

        public CancellationToken ConnectionCancellationToken { get; private set; }

        public bool PublishedBeforeDisconnect { get; private set; }

        public bool FailFirstPublish { get; set; }

        public int ConnectionAttempts => _connectionAttempts;

        public async Task ConnectAsync()
        {
            _subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await Client.ConnectAsync();
            await _subscribed.Task.WaitAsync(Timeout);
        }

        public void LoseConnection()
        {
            _connectionUnavailable = true;
            _isConnected = false;
        }

        // MQTTnet doesn't fail when the broker rejects the connection
        public void RejectConnection()
        {
            _connectionUnavailable = false;
            _connectionRejected = true;
        }

        public void RestoreConnection()
        {
            _connectionUnavailable = false;
            _connectionRejected = false;
        }

        public void BlockConnection(bool reportConnected = false)
        {
            _reportConnectedWhileBlocked = reportConnected;
            _connectionBlocked = true;
        }

        public void UnblockConnection() => _connectionBlocked = false;

        // The next connection attempt completes, successfully or not, only when released
        public void HoldNextConnection() => _connectionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseConnection() => _connectionGate?.TrySetResult();

        // The client stays connected until the disconnection is released
        public void HoldDisconnection() =>
            _disconnectionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseDisconnection() => _disconnectionGate?.TrySetResult();

        // Executed after the state of the connection was read and before it's returned
        public void OnNextConnectionCheck(Action action) => _onNextConnectionCheck = action;

        public void Produce(byte number, Action<IBrokerMessageIdentifier?> onSuccess, Action<Exception> onError) =>
            Client.Produce([number], null, _endpoint, onSuccess, onError);

        public Task ProduceAsync(byte number) => ProduceAsync([number], null);

        public Task ProduceAsync(byte[]? content, IReadOnlyCollection<MessageHeader>? headers)
        {
            TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Client.Produce(content, headers, _endpoint, _ => completion.SetResult(true), completion.SetException);

            return completion.Task;
        }

        public async ValueTask DisposeAsync()
        {
            ReleaseDisconnection();
            ReleasePublish.TrySetResult(true);
            await Client.DisposeAsync();
            Producer.Dispose();
            _nativeClient.Dispose();
        }
    }

    // Runs the registered action (once) when the specified event is logged, to deterministically reproduce specific
    // interleavings
    private sealed class HookLogger : ISilverbackLogger, ILogger
    {
        private readonly ConcurrentDictionary<int, Action> _hooks = new();

        public ILogger InnerLogger => this;

        public void OnLog(LogEvent logEvent, Action action) => _hooks[logEvent.EventId.Id] = action;

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (_hooks.TryRemove(eventId.Id, out Action? action))
                action.Invoke();
        }
    }
}
