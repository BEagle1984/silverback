// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.TestHost;

// The calls that stop, start, disconnect or reconnect the consumer, made by the code processing its messages or while they are processed. The
// scenarios are the same for all the brokers.
public abstract class LifecycleCallsTestsBase : E2ETests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<string?> _receivedMessages = new();

    protected LifecycleCallsTestsBase(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    public enum SubscriberType
    {
        SingleMessage,

        Batch,

        Stream
    }

    public static TheoryData<SubscriberType, LifecycleCall> SubscriberCalls =>
        new MatrixTheoryData<SubscriberType, LifecycleCall>(Enum.GetValues<SubscriberType>(), Enum.GetValues<LifecycleCall>());

    private IConsumer Consumer => Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

    private LifecycleCaller Caller
    {
        get => field.ShouldNotBeNull();
        set;
    }

    [Theory]
    [MemberData(nameof(SubscriberCalls))]
    public async Task LifecycleCall_ShouldBeCarriedOut_WhenAwaitedBySubscriber(SubscriberType subscriberType, LifecycleCall call)
    {
        await RunHostAsync(
            call,
            (_, _, _) => Caller.CallOnceAsync(),
            subscriberType);

        await ProduceAsync("1");
        await Caller.WaitUntilCarriedOutAsync();

        await ShouldConsumeAgainAsync();
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.StopWithoutWaiting)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    [InlineData(LifecycleCall.TriggerReconnect)]
    public async Task LifecycleCall_ShouldLeaveIncompleteBatchToBeConsumedAgain_WhenSubscriberReturnsRightAfterIt(LifecycleCall call)
    {
        await RunHostAsync(
            call,
            (_, _, _) => Caller.CallOnceAsync(),
            SubscriberType.Batch,
            isFirstBatchAbandoned: true);

        await ProduceAsync("1");
        await Caller.WaitUntilCarriedOutAsync();
        await Caller.ResumeAsync();

        await WaitUntilAsync(() => _receivedMessages.Count == 2);
        _receivedMessages.ShouldBe(["1", "1"]);
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.StopAndStart)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    [InlineData(LifecycleCall.TriggerReconnect)]
    public async Task LifecycleCall_ShouldReturn_WhenAwaitedBySubscriberThatStopIsWaitingFor(LifecycleCall call)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            call,
            async (_, _, cancellationToken) =>
            {
                processingStarted.TrySetResult();

                // Canceled by the stop, which waits for this processing holding the lifecycle lock
                await WaitUntilCanceledAsync(cancellationToken);
                await Caller.CallOnceAsync();
            });

        await ProduceAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
        await Caller.WaitUntilReturnedAsync();

        if (call == LifecycleCall.TriggerReconnect)
        {
            // Outdated by the stop
            await Task.Delay(100);
            Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
            Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        }
        else
        {
            await Caller.WaitUntilCarriedOutAfterStopAsync();
        }
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.StopAndStart)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    [InlineData(LifecycleCall.TriggerReconnect)]
    public async Task LifecycleCall_ShouldBeCarriedOut_WhenAwaitedByErrorPolicyCallback(LifecycleCall call)
    {
        await RunHostAsync(
            call,
            (message, _, _) => FailFirstMessage(message),
            configureServices: builder =>
                builder.AddSingletonErrorPolicyCallback(new CallingErrorPolicyCallback(() => Caller.CallOnceAsync())));

        await ProduceAsync("1");
        await Caller.WaitUntilCarriedOutAsync();

        await ShouldConsumeAgainAsync();
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    public async Task LifecycleCall_ShouldBeCarriedOut_WhenAwaitedByAbortedHandler(LifecycleCall call)
    {
        await RunHostAsync(
            call,
            (message, context, _) =>
            {
                context.GetConsumerPipelineContext().TransactionManager.Aborted.AddHandler(_ => new ValueTask(Caller.CallOnceAsync()));

                return FailFirstMessage(message);
            });

        await ProduceAsync("1");
        await Caller.WaitUntilCarriedOutAsync();

        await ShouldConsumeAgainAsync();
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    public async Task LifecycleCall_ShouldReturn_WhenAwaitedByCancellationCallbackOfSubscriber(LifecycleCall call)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            call,
            async (_, _, cancellationToken) =>
            {
                await using CancellationTokenRegistration registration =
                    cancellationToken.Register(() => Caller.CallOnceAsync().Wait(Timeout, CancellationToken.None));
                processingStarted.TrySetResult();
                await Caller.WaitUntilReturnedAsync();
            });

        await ProduceAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        await Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await Caller.WaitUntilCarriedOutAfterStopAsync();
    }

    [Theory]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    public async Task LifecycleCall_ShouldReturn_WhenAwaitedBySubscriberAfterFailureOnOtherChannel(LifecycleCall call)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hasFailed = false;

        await RunHostAsync(
            call,
            async (message, _, cancellationToken) =>
            {
                if (message.ContentEventOne == "failing" && !hasFailed)
                {
                    await processingStarted.Task.WaitAsync(Timeout, CancellationToken.None);
                    hasFailed = true;
                    throw new InvalidOperationException("Processing failed.");
                }

                if (processingStarted.TrySetResult())
                {
                    // Canceled by the stop requested by the failed message, whose disconnection waits for this processing
                    await WaitUntilCanceledAsync(cancellationToken);
                    await Caller.CallOnceAsync();
                }
            },
            channelsCount: 2,
            configureErrorPolicy: policy => policy.Stop());

        await ProduceAsync("processed");
        await ProduceAsync("failing", 1);
        await Caller.WaitUntilReturnedAsync();

        // Whether the client is connected again depends on which of the disconnection and the reconnection is requested last
        await AsyncTestingUtil.WaitAsync(
            async () =>
            {
                await Consumer.Client.ConnectAsync().AsTask().WaitAsync(Timeout);

                return _receivedMessages.Count(content => content == "failing") == 2;
            },
            Timeout);
        _receivedMessages.Count(content => content == "failing").ShouldBe(2);
    }

    [Theory]
    [InlineData(LifecycleCall.Stop)]
    [InlineData(LifecycleCall.Disconnect)]
    [InlineData(LifecycleCall.Reconnect)]
    public async Task LifecycleCall_ShouldBeCarriedOut_WhenAwaitedByTaskStartedBySubscriber(LifecycleCall call)
    {
        await RunHostAsync(
            call,
            (_, _, _) =>
            {
                Task.Run(() => Caller.CallOnceAsync(), CancellationToken.None).FireAndForget();

                return Task.CompletedTask;
            });

        await ProduceAsync("1");
        await Caller.WaitUntilCarriedOutAsync();

        await ShouldConsumeAgainAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectAsync_ShouldLeaveConsumerStopped_WhenStoppedByUser(bool isStoppedWhileConnecting)
    {
        await RunHostAsync((_, _, _) => Task.CompletedTask);

        if (isStoppedWhileConnecting)
            Consumer.Client.Initializing.AddHandler(_ => Consumer.StopAsync());
        else
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        await ShouldConsumeOnlyOnceStartedAsync();
    }

    [Fact]
    public async Task ReconnectAsync_ShouldLeaveConsumerStopped_WhenSubscriberStopsItRightAfter()
    {
        TaskCompletionSource called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            async (_, _, _) =>
            {
                if (called.Task.IsCompleted)
                    return;

                await Consumer.Client.ReconnectAsync();
                await Consumer.StopAsync();
                called.TrySetResult();
            });
        TaskCompletionSource connectedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Consumer.Client.Initialized.AddHandler(_ =>
        {
            connectedAgain.TrySetResult();

            return ValueTask.CompletedTask;
        });

        await ProduceAsync("1");
        await called.Task.WaitAsync(Timeout);
        await connectedAgain.Task.WaitAsync(Timeout);
        await ProduceAsync("2");

        // Leaves a start made by mistake the time to run
        await Task.Delay(200);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        _receivedMessages.ShouldNotContain("2");

        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Contains("2"));
    }

    [Fact]
    public async Task ConnectAsync_ShouldLeaveConsumerStopped_WhenStoppedByUserWhileConnecting()
    {
        await RunHostAsync((_, _, _) => Task.CompletedTask);
        await Consumer.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Consumer.Client.Initializing.AddHandler(_ => Consumer.StopAsync());

        await Consumer.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await ShouldConsumeOnlyOnceStartedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldDecideWhetherReconnectionStartsConsumer_WhenCalledBeforeOrAfterConnectAsync(bool isStoppedAfterward)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunHostAsync(async (_, _, _) =>
        {
            processingStarted.TrySetResult();
            await releaseProcessing.Task.WaitAsync(Timeout, CancellationToken.None);
        });
        await ProduceAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        // The subscriber delays the reconnection
        Task reconnecting = Consumer.Client.ReconnectAsync().AsTask();
        await WaitUntilAsync(() => Consumer.Client.Status == ClientStatus.Disconnecting);

        if (!isStoppedAfterward)
            await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        Task disconnecting = Consumer.Client.DisconnectAsync().AsTask();
        Task connecting = Consumer.Client.ConnectAsync().AsTask();

        if (isStoppedAfterward)
            await Consumer.StopAsync(false).AsTask().WaitAsync(Timeout);

        releaseProcessing.SetResult();
        await Task.WhenAll(reconnecting, disconnecting, connecting).WaitAsync(Timeout);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        await ProduceAsync("2");

        if (isStoppedAfterward)
        {
            // Leaves a start made by mistake the time to run
            await Task.Delay(200);
            Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
            _receivedMessages.ShouldNotContain("2");

            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        }

        await WaitUntilAsync(() => _receivedMessages.Contains("2"));
    }

    // The first stop is still notifying the subscriber when the client is disconnected and connected again
    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "The callback returns before the disposal")]
    public async Task ConnectAsync_ShouldStartConsumer_WhenEarlierStopsAreStillInProgress()
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseNotification = new();
        await RunHostAsync(async (_, _, cancellationToken) =>
        {
            if (!processingStarted.TrySetResult())
                return;

            cancellationToken.Register(() =>
            {
                notified.TrySetResult();
                releaseNotification.Wait(Timeout);
            });
            await WaitUntilCanceledAsync(cancellationToken);
        });
        await ProduceAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        Task firstStop = Consumer.StopAsync().AsTask();
        await notified.Task.WaitAsync(Timeout);
        Task start = Consumer.StartAsync().AsTask();
        Task secondStop = Consumer.StopAsync().AsTask();
        await Consumer.Client.DisconnectAsync().AsTask().WaitAsync(Timeout);
        Task connecting = Consumer.Client.ConnectAsync().AsTask();
        firstStop.IsCompleted.ShouldBeFalse();
        releaseNotification.Set();
        await Task.WhenAll(firstStop, start, secondStop, connecting).WaitAsync(Timeout);

        await ProduceAsync("2");
        await WaitUntilAsync(() => _receivedMessages.Contains("2"));
    }

    [Fact]
    public async Task ReconnectAsync_ShouldNotPreventDisconnection_WhenStopIsRequestedByErrorPolicy()
    {
        TaskCompletionSource processingCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            async (message, _, cancellationToken) =>
            {
                if (_receivedMessages.Count(content => content == message.ContentEventOne) > 1)
                    return;

                if (message.ContentEventOne == "failing")
                {
                    await processingStarted.Task.WaitAsync(Timeout, CancellationToken.None);
                    throw new InvalidOperationException("Processing failed.");
                }

                processingStarted.TrySetResult();
                await WaitUntilCanceledAsync(cancellationToken);
                processingCanceled.TrySetResult();
                await releaseProcessing.Task.WaitAsync(Timeout, CancellationToken.None);
            },
            channelsCount: 2,
            configureErrorPolicy: policy => policy.Stop());

        await ProduceAsync("processed");
        await ProduceAsync("failing", 1);
        await processingCanceled.Task.WaitAsync(Timeout);

        await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);
        releaseProcessing.SetResult();

        await WaitUntilAsync(() => Consumer.Client.Status == ClientStatus.Disconnected);
        await Task.Delay(100);
        Consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await Consumer.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Count(content => content == "failing") == 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnection_ShouldLetConsumerRunAgain_WhenProcessingFailsMeanwhile(bool isTriggeredByConsumer)
    {
        TaskCompletionSource processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await RunHostAsync(
            async (_, _, cancellationToken) =>
            {
                if (_receivedMessages.Count > 1)
                    return;

                processingStarted.TrySetResult();
                await WaitUntilCanceledAsync(cancellationToken);

                // Not because of the cancellation
                throw new InvalidOperationException("Processing failed.");
            },
            configureErrorPolicy: policy => policy.Stop());

        await ProduceAsync("1");
        await processingStarted.Task.WaitAsync(Timeout);

        if (isTriggeredByConsumer)
            await Consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        else
            await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        await WaitUntilAsync(() => _receivedMessages.Count == 2);
        await ProduceAsync("2");
        await WaitUntilAsync(() => _receivedMessages.Count == 3);
        _receivedMessages.ShouldBe(["1", "1", "2"]);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Consuming);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnection_ShouldEndRetryDelay(bool isTriggeredByConsumer)
    {
        await RunHostAsync(
            (_, _, _) => _receivedMessages.Count == 1
                ? throw new InvalidOperationException("Processing failed.")
                : Task.CompletedTask,
            configureErrorPolicy: policy => policy.Retry(1, retry => retry.WithInterval(TimeSpan.FromHours(1))));
        await ProduceAsync("1");
        await WaitUntilAsync(() => _receivedMessages.Count == 1);

        // Leaves the policy the time to begin the delay
        await Task.Delay(200);

        if (isTriggeredByConsumer)
            await Consumer.TriggerReconnectAsync().AsTask().WaitAsync(Timeout);
        else
            await Consumer.Client.ReconnectAsync().AsTask().WaitAsync(Timeout);

        await WaitUntilAsync(() => _receivedMessages.Count == 2);
        _receivedMessages.ShouldBe(["1", "1"]);
    }

    protected static void ConfigureEndpoint<TConfiguration, TBuilder>(
        ConsumerEndpointConfigurationBuilder<TestEventOne, TConfiguration, TBuilder> endpoint,
        SubscriberType subscriberType,
        Action<IErrorPolicyBuilder> configureErrorPolicy)
        where TConfiguration : ConsumerEndpointConfiguration
        where TBuilder : ConsumerEndpointConfigurationBuilder<TestEventOne, TConfiguration, TBuilder>
    {
        switch (subscriberType)
        {
            case SubscriberType.Batch:
                endpoint.OnError(configureErrorPolicy).EnableBatchProcessing(3, TimeSpan.FromMilliseconds(500));
                break;
            case SubscriberType.Stream:
                // Only the default error policy is supported
                endpoint.AllowStreaming();
                break;
            default:
                endpoint.OnError(configureErrorPolicy);
                break;
        }
    }

    // Adds the mocked broker and a client consuming from as many partitions or channels as specified
    protected abstract void AddBroker(
        SilverbackBuilder builder,
        int channelsCount,
        SubscriberType subscriberType,
        Action<IErrorPolicyBuilder> configureErrorPolicy);

    protected abstract Task ProduceAsync(string content, int channel = 0);

    private static Task FailFirstMessage(TestEventOne message) =>
        message.ContentEventOne == "1"
            ? throw new InvalidOperationException("Processing failed.")
            : Task.CompletedTask;

    private static Task WaitUntilCanceledAsync(CancellationToken cancellationToken) =>
        Task.WhenAny(Task.Delay(System.Threading.Timeout.Infinite, cancellationToken));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await AsyncTestingUtil.WaitAsync(condition, Timeout);

        // The wait doesn't throw when it times out
        condition.Invoke().ShouldBeTrue();
    }

    private async Task ShouldConsumeAgainAsync()
    {
        await Caller.ResumeAsync();
        await ProduceAsync("2");

        await WaitUntilAsync(() => _receivedMessages.Contains("2"));
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
    }

    private async Task ShouldConsumeOnlyOnceStartedAsync()
    {
        await ProduceAsync("1");

        // Leaves a start made by mistake the time to run
        await Task.Delay(200);
        Consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        Consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        _receivedMessages.ShouldBeEmpty();

        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        await WaitUntilAsync(() => _receivedMessages.Contains("1"));
    }

    private async Task RunHostAsync(
        LifecycleCall call,
        Func<TestEventOne, ISilverbackContext, CancellationToken, Task> handler,
        SubscriberType subscriberType = SubscriberType.SingleMessage,
        bool isFirstBatchAbandoned = false,
        int channelsCount = 1,
        Action<IErrorPolicyBuilder>? configureErrorPolicy = null,
        Action<SilverbackBuilder>? configureServices = null)
    {
        await RunHostAsync(handler, subscriberType, isFirstBatchAbandoned, channelsCount, configureErrorPolicy, configureServices);

        Caller = new LifecycleCaller(call, Consumer);
    }

    private async Task RunHostAsync(
        Func<TestEventOne, ISilverbackContext, CancellationToken, Task> handler,
        SubscriberType subscriberType = SubscriberType.SingleMessage,
        bool isFirstBatchAbandoned = false,
        int channelsCount = 1,
        Action<IErrorPolicyBuilder>? configureErrorPolicy = null,
        Action<SilverbackBuilder>? configureServices = null)
    {
        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder builder = services.AddLogging().AddSilverback();
            AddBroker(builder, channelsCount, subscriberType, configureErrorPolicy ?? (policy => policy.Skip()));

            if (subscriberType == SubscriberType.SingleMessage)
                builder.AddDelegateSubscriber<TestEventOne, ISilverbackContext, CancellationToken>(HandleMessageAsync);
            else
                builder.AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>, ISilverbackContext, CancellationToken>(HandleSequenceAsync);

            configureServices?.Invoke(builder);
        });

        async Task HandleMessageAsync(TestEventOne message, ISilverbackContext context, CancellationToken cancellationToken)
        {
            _receivedMessages.Enqueue(message.ContentEventOne);
            await handler.Invoke(message, context, cancellationToken);
        }

        async Task HandleSequenceAsync(
            IAsyncEnumerable<TestEventOne> messages,
            ISilverbackContext context,
            CancellationToken cancellationToken)
        {
            await foreach (TestEventOne message in messages.WithCancellation(cancellationToken))
            {
                await HandleMessageAsync(message, context, cancellationToken);

                if (isFirstBatchAbandoned && _receivedMessages.Count == 1)
                    return;
            }
        }
    }

    private sealed class CallingErrorPolicyCallback : ISkipMessageErrorPolicyCallback
    {
        private readonly Func<Task> _callback;

        public CallingErrorPolicyCallback(Func<Task> callback)
        {
            _callback = callback;
        }

        public Task OnSkippingMessageAsync(IInboundEnvelope envelope, Exception exception) => _callback.Invoke();
    }
}
