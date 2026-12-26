// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Consuming.Transaction;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.TestTypes;
using Silverback.Tests.Logging;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.ErrorHandling;

public class RetryErrorPolicyTests
{
    private readonly TestErrorPolicyCallback _callback = new();

    private readonly ServiceProvider _serviceProvider;

    public RetryErrorPolicyTests()
    {
        ServiceCollection services = [];

        services
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddFakeLogger()
            .AddSilverback()
            .WithConnectionToMessageBroker()
            .AddSingletonErrorPolicyCallback(_callback);

        _serviceProvider = services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(0, 0, 1.0, null)]
    [InlineData(1, 1, 0.5, 1)]
    public void Validate_ShouldNotThrow_WhenPolicyIsValid(int initialDelay, int delayIncrement, double delayFactor, int? maxDelay)
    {
        RetryErrorPolicy policy = new()
        {
            InitialDelay = TimeSpan.FromTicks(initialDelay),
            DelayIncrement = TimeSpan.FromTicks(delayIncrement),
            DelayFactor = delayFactor,
            MaxDelay = maxDelay == null ? null : TimeSpan.FromTicks(maxDelay.Value),
            MaxFailedAttempts = 1
        };

        Action act = policy.Validate;

        act.ShouldNotThrow();
    }

    [Fact]
    public void Validate_ShouldThrow_WhenInitialDelayIsNegative()
    {
        RetryErrorPolicy policy = new() { InitialDelay = TimeSpan.FromTicks(-1) };

        Action act = policy.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("RetryErrorPolicy.InitialDelay must be greater than or equal to zero.");
    }

    [Fact]
    public void Validate_ShouldThrow_WhenDelayIncrementIsNegative()
    {
        RetryErrorPolicy policy = new() { DelayIncrement = TimeSpan.FromTicks(-1) };

        Action act = policy.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("RetryErrorPolicy.DelayIncrement must be greater than or equal to zero.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void Validate_ShouldThrow_WhenDelayFactorIsNotPositive(double delayFactor)
    {
        RetryErrorPolicy policy = new() { DelayFactor = delayFactor };

        Action act = policy.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("RetryErrorPolicy.DelayFactor must be greater than zero.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ShouldThrow_WhenMaxDelayIsNotPositive(int maxDelay)
    {
        RetryErrorPolicy policy = new() { MaxDelay = TimeSpan.FromTicks(maxDelay) };

        Action act = policy.Validate;

        act.ShouldThrow<BrokerConfigurationException>().Message
            .ShouldBe("RetryErrorPolicy.MaxDelay must be greater than zero.");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(7, false)]
    public void CanHandle_ShouldEvaluateFailedAttempts(int failedAttempts, bool expectedResult)
    {
        RetryErrorPolicy policy = new()
        {
            MaxFailedAttempts = 3
        };
        IErrorPolicyImplementation policyImplementation = policy.Build(_serviceProvider);

        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))
        ];

        InboundEnvelope envelope = new(
            rawMessage,
            headers,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        bool canHandle = policyImplementation.CanHandle(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, _serviceProvider),
            new InvalidOperationException("test"));

        canHandle.ShouldBe(expectedResult);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public void CanHandle_ShouldIgnoreFailedAttempts_WhenMaxFailedAttemptsIsNotSet(int failedAttempts)
    {
        IErrorPolicyImplementation policy = new RetryErrorPolicy().Build(_serviceProvider);

        MemoryStream rawMessage = new();
        MessageHeader[] headers =
        [
            new(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))
        ];

        InboundEnvelope envelope = new(
            rawMessage,
            headers,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        bool canHandle = policy.CanHandle(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, _serviceProvider),
            new InvalidOperationException("test"));

        canHandle.ShouldBe(true);
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldReturnTrue()
    {
        RetryErrorPolicy policy = new()
        {
            MaxFailedAttempts = 3
        };
        IErrorPolicyImplementation policyImplementation = policy.Build(_serviceProvider);

        InboundEnvelope envelope = new(
            "hey oh!",
            Stream.Null,
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        bool result = await policyImplementation.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, _serviceProvider),
            new InvalidOperationException("test"));

        result.ShouldBeTrue();
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldRollbackOffsetAndAbortTransaction()
    {
        RetryErrorPolicy policy = new()
        {
            MaxFailedAttempts = 3
        };
        IErrorPolicyImplementation policyImplementation = policy.Build(_serviceProvider);
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());

        IConsumerTransactionManager? transactionManager = Substitute.For<IConsumerTransactionManager>();

        await policyImplementation.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(
                envelope,
                _serviceProvider,
                transactionManager),
            new InvalidOperationException("test"));

        await transactionManager.Received(1).RollbackAsync(
            Arg.Any<InvalidOperationException>(),
            false,
            true,
            false);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 30)]
    [InlineData(3, 50)]
    public async Task HandleErrorAsync_ShouldApplyIncrementalDelay(int failedAttempts, int expectedDelay)
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        LoggerSubstitute<RetryErrorPolicy> logger = (LoggerSubstitute<RetryErrorPolicy>)serviceProvider.GetRequiredService<ILogger<RetryErrorPolicy>>();
        IErrorPolicyImplementation policy = new RetryErrorPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(10),
            DelayIncrement = TimeSpan.FromMilliseconds(20)
        }.Build(serviceProvider);
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            [new MessageHeader(DefaultMessageHeaders.FailedAttempts, failedAttempts.ToString(CultureInfo.InvariantCulture))],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        Task<bool> handleTask = policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, serviceProvider),
            new InvalidOperationException("test"));

        await timeProvider.WaitForStartedTimersAsync(1);
        handleTask.IsCompleted.ShouldBeFalse();

        (await timeProvider.ElapseNextTimerAsync()).ShouldBe(TimeSpan.FromMilliseconds(expectedDelay));
        (await handleTask.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();

        // The first retry is delayed by the initial delay and the increment is added at each subsequent retry
        logger.Received(
            LogLevel.Trace,
            null,
            $"Waiting {expectedDelay} milliseconds before retrying to process the message(s). | EndpointName: test, BrokerMessageId: 42",
            1999);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandleErrorAsync_ShouldInterruptDelay_WhenConsumerIsStoppedOrDelaysAreCanceled(bool isStopped)
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        IErrorPolicyImplementation policy = new RetryErrorPolicy
        {
            InitialDelay = TimeSpan.FromHours(1)
        }.Build(serviceProvider);
        IConsumer consumer = Substitute.For<IConsumer>();
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            [new MessageHeader(DefaultMessageHeaders.FailedAttempts, 1)],
            TestConsumerEndpoint.GetDefault(),
            consumer,
            new TestOffset("a", "42"));
        using CancellationTokenSource stoppingTokenSource = new();
        ConsumerPipelineContext context = new(
            envelope,
            consumer,
            Substitute.For<ISequenceStore>(),
            [],
            serviceProvider)
        {
            StoppingToken = stoppingTokenSource.Token,
            TransactionManager = Substitute.For<IConsumerTransactionManager>()
        };

        Task<bool> handleTask = policy.HandleErrorAsync(context, new InvalidOperationException("test"));
        await timeProvider.WaitForStartedTimersAsync(1);
        handleTask.IsCompleted.ShouldBeFalse();

        // The revocation of the partitions doesn't cancel the stopping token
        if (isStopped)
            await stoppingTokenSource.CancelAsync();
        else
            context.Incarnation.CancelDelays();

        (await handleTask.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldThrow_WhenDelayIsTooLong()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        IErrorPolicyImplementation policy = new RetryErrorPolicy
        {
            InitialDelay = TimeSpan.FromDays(60)
        }.Build(serviceProvider);
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            [new MessageHeader(DefaultMessageHeaders.FailedAttempts, 1)],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        Task<bool> handleTask = policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, serviceProvider),
            new InvalidOperationException("test"));

        // The consumer is stopped, instead of retrying without any delay
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => handleTask);
    }

    [Fact]
    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Awaited")]
    public async Task HandleErrorAsync_ShouldNotBlockAdvancingClock_WhenDelayElapses()
    {
        ObservableFakeTimeProvider timeProvider = new();
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton<TimeProvider>(timeProvider)
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        using ManualResetEventSlim clockAdvanced = new();
        bool? hasReturnedFromAdvance = null;
        IErrorPolicyImplementation policy = new RetryErrorPolicy
        {
            InitialDelay = TimeSpan.FromHours(1),
            MessageToPublishFactory = (_, _) =>
            {
                hasReturnedFromAdvance = clockAdvanced.Wait(TimeSpan.FromSeconds(5));
                return null;
            }
        }.Build(serviceProvider);
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            [new MessageHeader(DefaultMessageHeaders.FailedAttempts, 1)],
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset("a", "42"));

        Task<bool> handleTask = policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, serviceProvider),
            new InvalidOperationException("test"));
        await timeProvider.ElapseNextTimerAsync();
        clockAdvanced.Set();

        await handleTask.WaitAsync(TimeSpan.FromSeconds(10));
        hasReturnedFromAdvance.ShouldBe(true);
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldLogAndTriggerReconnect_WhenRollbackFails()
    {
        IServiceProvider serviceProvider = ServiceProviderHelper.GetScopedServiceProvider(services => services
            .AddSingleton(Substitute.For<IHostApplicationLifetime>())
            .AddLoggerSubstitute(LogLevel.Trace)
            .AddSilverback()
            .WithConnectionToMessageBroker());
        LoggerSubstitute<RetryErrorPolicy> logger = (LoggerSubstitute<RetryErrorPolicy>)serviceProvider.GetRequiredService<ILogger<RetryErrorPolicy>>();
        IErrorPolicyImplementation policy = new RetryErrorPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(10)
        }.Build(serviceProvider);
        IConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            [new MessageHeader(DefaultMessageHeaders.FailedAttempts, 1)],
            TestConsumerEndpoint.GetDefault(),
            consumer,
            new TestOffset("a", "42"));
        IConsumerTransactionManager transactionManager = Substitute.For<IConsumerTransactionManager>();
        transactionManager.RollbackAsync(Arg.Any<Exception?>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("Rollback failed.")));

        bool result = await policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, serviceProvider, transactionManager, consumer),
            new InvalidOperationException("test"));

        // The message can't be retried without rolling back: the consumer is reconnected instead, without delaying the retry
        result.ShouldBeTrue();
        consumer.ShouldHaveReceivedReconnectRequest();
        logger.Received(LogLevel.Warning, typeof(InvalidOperationException), eventId: 1061, exceptionMessage: "Rollback failed.");
        logger.DidNotReceive(LogLevel.Trace, null, eventId: 1999);
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldNotTriggerReconnect_WhenRollbackSucceeds()
    {
        IErrorPolicyImplementation policy = new RetryErrorPolicy().Build(_serviceProvider);
        IConsumer consumer = RequestHandlingConsumer.CreateSubstitute();
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            null,
            TestConsumerEndpoint.GetDefault(),
            consumer,
            new TestOffset());

        bool result = await policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, _serviceProvider, consumer: consumer),
            new InvalidOperationException("test"));

        result.ShouldBeTrue();
        consumer.ShouldNotHaveReceivedReconnectRequest();
    }

    [Fact]
    public async Task HandleErrorAsync_ShouldInvokeCallbacks()
    {
        IErrorPolicyImplementation policy = new RetryErrorPolicy().Build(_serviceProvider);
        InboundEnvelope envelope = new(
            "hey oh!",
            new MemoryStream(),
            null,
            TestConsumerEndpoint.GetDefault(),
            Substitute.For<IConsumer>(),
            new TestOffset());
        InvalidOperationException exception = new("test");

        await policy.HandleErrorAsync(
            ConsumerPipelineContextHelper.CreateSubstitute(envelope, _serviceProvider),
            exception);

        _callback.Invocations.ShouldBe([nameof(IRetryErrorPolicyCallback.OnRetryingMessageAsync)]);
        _callback.Envelopes.ShouldBe([envelope]);
        _callback.Exceptions.ShouldBe([exception]);
    }
}
