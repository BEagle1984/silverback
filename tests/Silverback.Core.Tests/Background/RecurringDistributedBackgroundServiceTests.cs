// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Background;
using Silverback.Configuration;
using Silverback.Diagnostics;
using Silverback.Lock;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Background;

public class RecurringDistributedBackgroundServiceTests
{
    [Fact]
    public async Task StartAsync_ShouldExecuteJob_WhenNoLockIsUsed()
    {
        bool executed = false;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider));
        await service.StartAsync(CancellationToken.None);

        await AsyncTestingUtil.WaitAsync(() => executed);
        executed.ShouldBeTrue();
    }

    [Fact]
    public async Task StartAsync_ShouldExecuteJob_WhenInMemoryLockIsUsed()
    {
        bool executed = false;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .UseInMemoryLock());
        IDistributedLockFactory lockFactory = serviceProvider
            .GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                executed = true;
                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(new InMemoryLockSettings("lock"), serviceProvider));
        await service.StartAsync(CancellationToken.None);

        await AsyncTestingUtil.WaitAsync(() => executed);
        executed.ShouldBeTrue();
    }

    [SuppressMessage("ReSharper", "AccessToModifiedClosure", Justification = "Interlocked access")]
    [Fact]
    public async Task StartAsync_ShouldNotExecuteInParallel_WhenInMemoryLockIsUsed()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        TaskCompletionSource<bool> started1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> started2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int executingCount = 0;
        int executedInParallel = 0;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback()
            .UseInMemoryLock());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        string lockName = $"shared-lock-{Guid.NewGuid():N}";
        using TestRecurringDistributedBackgroundService service1 = new(
            stoppingToken => ExecuteTask(stoppingToken, started1),
            lockFactory.GetDistributedLock(new InMemoryLockSettings(lockName), serviceProvider));
        using TestRecurringDistributedBackgroundService service2 = new(
            stoppingToken => ExecuteTask(stoppingToken, started2),
            lockFactory.GetDistributedLock(new InMemoryLockSettings(lockName), serviceProvider));

        service2.DistributedLock.ShouldBeSameAs(service1.DistributedLock);

        async Task ExecuteTask(CancellationToken stoppingToken, TaskCompletionSource<bool> started)
        {
            if (Interlocked.Increment(ref executingCount) > 1)
                Interlocked.Exchange(ref executedInParallel, 1);

            try
            {
                started.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            }
            finally
            {
                Interlocked.Decrement(ref executingCount);
            }
        }

        try
        {
            await service1.StartAsync(CancellationToken.None);
            await service2.StartAsync(CancellationToken.None);

            await Task.WhenAny(started1.Task, started2.Task).WaitAsync(timeout);
            (started1.Task.IsCompleted && started2.Task.IsCompleted).ShouldBeFalse();

            if (started1.Task.IsCompleted)
                await service1.StopAsync(CancellationToken.None).WaitAsync(timeout);
            else
                await service2.StopAsync(CancellationToken.None).WaitAsync(timeout);

            await Task.WhenAll(started1.Task, started2.Task).WaitAsync(timeout);
            executedInParallel.ShouldBe(0);
        }
        finally
        {
            await Task.WhenAll(
                service1.StopAsync(CancellationToken.None),
                service2.StopAsync(CancellationToken.None)).WaitAsync(timeout);
        }

        executingCount.ShouldBe(0);
    }

    [Fact]
    public async Task StartAsync_ShouldExecuteJobAgainAfterDelay()
    {
        DateTime? firstExecution = null;
        DateTime? secondExecution = null;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                if (firstExecution == null)
                    firstExecution = DateTime.UtcNow;
                else if (secondExecution == null)
                    secondExecution = DateTime.UtcNow;

                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider));
        await service.StartAsync(CancellationToken.None);

        await AsyncTestingUtil.WaitAsync(() => secondExecution != null);

        firstExecution.ShouldNotBeNull();
        secondExecution.ShouldNotBeNull();
        (secondExecution.Value - firstExecution.Value).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(90));
    }

    [Fact]
    public async Task StopAsync_ShouldStopExecution()
    {
        int executions = 0;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                executions++;
                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider));
        await service.StartAsync(CancellationToken.None);

        await AsyncTestingUtil.WaitAsync(() => executions > 1);
        executions.ShouldBeGreaterThan(0);

        await service.StopAsync(CancellationToken.None);

        int executionsBeforeStop = executions;
        await Task.Delay(100);

        executions.ShouldBe(executionsBeforeStop);
    }

    [Fact]
    public async Task PauseAndResume_ShouldPauseAndResumeExecution()
    {
        int executions = 0;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider
            .GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                executions++;
                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider));
        await service.StartAsync(CancellationToken.None);

        await AsyncTestingUtil.WaitAsync(() => executions > 1);
        executions.ShouldBeGreaterThan(0);

        service.Pause();

        int executionsBeforePause = executions;
        await Task.Delay(100);
        executions.ShouldBe(executionsBeforePause);

        service.Resume();

        await AsyncTestingUtil.WaitAsync(() => executions > executionsBeforePause);
        executions.ShouldBeGreaterThan(executionsBeforePause);
    }

    [Fact]
    public async Task StartAsync_ShouldSleepBetweenExecutions()
    {
        LoggerSubstitute<RecurringDistributedBackgroundService> logger = new(LogLevel.Trace);
        TaskCompletionSource executedTwice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                if (Interlocked.Increment(ref executions) == 2)
                    executedTwice.TrySetResult();

                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider),
            TimeSpan.FromMilliseconds(10),
            CreateSilverbackLogger(logger));
        await service.StartAsync(CancellationToken.None);

        await executedTwice.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        logger.Received(LogLevel.Debug, null, eventId: 52);
    }

    [Fact]
    public async Task StartAsync_ShouldExecuteJobAgainWithoutSleeping_WhenIntervalIsZero()
    {
        LoggerSubstitute<RecurringDistributedBackgroundService> logger = new(LogLevel.Trace);
        TaskCompletionSource executedThreeTimes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;

        IServiceProvider serviceProvider = ServiceProviderHelper.GetServiceProvider(services => services
            .AddFakeLogger()
            .AddSilverback());
        IDistributedLockFactory lockFactory = serviceProvider.GetRequiredService<IDistributedLockFactory>();

        using TestRecurringDistributedBackgroundService service = new(
            _ =>
            {
                if (Interlocked.Increment(ref executions) == 3)
                    executedThreeTimes.TrySetResult();

                return Task.CompletedTask;
            },
            lockFactory.GetDistributedLock(null, serviceProvider),
            TimeSpan.Zero,
            CreateSilverbackLogger(logger));
        await service.StartAsync(CancellationToken.None);

        await executedThreeTimes.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        logger.DidNotReceive(LogLevel.Debug, null, eventId: 52);
    }

    private static SilverbackLogger<RecurringDistributedBackgroundService> CreateSilverbackLogger(
        LoggerSubstitute<RecurringDistributedBackgroundService> logger) =>
        new(new MappedLevelsLogger<RecurringDistributedBackgroundService>([], logger));

    private sealed class TestRecurringDistributedBackgroundService : RecurringDistributedBackgroundService
    {
        private readonly Func<CancellationToken, Task> _task;

        public TestRecurringDistributedBackgroundService(
            Func<CancellationToken, Task> task,
            IDistributedLock distributedLock,
            TimeSpan? interval = null,
            ISilverbackLogger<RecurringDistributedBackgroundService>? logger = null)
            : base(
                interval ?? TimeSpan.FromMilliseconds(100),
                distributedLock,
                logger ?? Substitute.For<ISilverbackLogger<RecurringDistributedBackgroundService>>())
        {
            DistributedLock = distributedLock;
            _task = task;
        }

        public new IDistributedLock DistributedLock { get; }

        protected override Task ExecuteLockedAsync(CancellationToken stoppingToken) => _task.Invoke(stoppingToken);
    }
}
