// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

// The calls that stop, start, disconnect or reconnect the consumer, made by the code processing its messages. The scenarios are the same
// for all the brokers.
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
            await Caller.WaitUntilCarriedOutAsync();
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

        await Caller.WaitUntilCarriedOutAsync();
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

    private async Task RunHostAsync(
        LifecycleCall call,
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

        Caller = new LifecycleCaller(call, Consumer);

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
