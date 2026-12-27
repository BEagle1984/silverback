// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;

namespace Silverback.Tests.Integration.E2E.TestTypes;

// Makes a call while a message is being processed, then checks its effect
public sealed class LifecycleCaller
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly LifecycleCall _call;

    private readonly IConsumer _consumer;

    private readonly TaskCompletionSource _returned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _connectionsCount;

    private int _previousConnectionsCount;

    private int _previousStatusChangesCount;

    private int _isInvoked;

    public LifecycleCaller(LifecycleCall call, IConsumer consumer)
    {
        _call = call;
        _consumer = consumer;

        _consumer.Client.Initialized.AddHandler(_ =>
        {
            Interlocked.Increment(ref _connectionsCount);

            return ValueTask.CompletedTask;
        });
    }

    // Only the first time, for the messages consumed afterward to be processed normally
    public async Task CallOnceAsync()
    {
        if (Interlocked.Exchange(ref _isInvoked, 1) == 1)
            return;

        _previousConnectionsCount = _connectionsCount;
        _previousStatusChangesCount = _consumer.StatusInfo.History.Count;

        switch (_call)
        {
            case LifecycleCall.Stop:
                await _consumer.StopAsync();
                break;
            case LifecycleCall.StopWithoutWaiting:
                await _consumer.StopAsync(false);
                break;
            case LifecycleCall.StopAndStart:
                await _consumer.StopAsync();
                await _consumer.StartAsync();
                break;
            case LifecycleCall.Disconnect:
                await _consumer.Client.DisconnectAsync();
                break;
            case LifecycleCall.Reconnect:
                await _consumer.Client.ReconnectAsync();
                break;
            case LifecycleCall.TriggerReconnect:
                await _consumer.TriggerReconnectAsync();
                break;
            default:
                throw new InvalidOperationException($"Unknown call {_call}.");
        }

        _returned.TrySetResult();
    }

    public Task WaitUntilReturnedAsync() => _returned.Task.WaitAsync(Timeout);

    public async Task WaitUntilCarriedOutAsync()
    {
        await WaitUntilReturnedAsync();

        switch (_call)
        {
            case LifecycleCall.Stop:
            case LifecycleCall.StopWithoutWaiting:
                await AsyncTestingUtil.WaitAsync(() => _consumer.StatusInfo.Status == ConsumerStatus.Stopped, Timeout);
                _consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
                _consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
                break;
            case LifecycleCall.Disconnect:
                await AsyncTestingUtil.WaitAsync(() => _consumer.Client.Status == ClientStatus.Disconnected, Timeout);
                _consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
                _consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
                break;
            default:
                await AsyncTestingUtil.WaitAsync(IsStartedAgain, Timeout);
                IsStartedAgain().ShouldBeTrue();
                _consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
                break;
        }
    }

    // The consumer must still be stopped after the call, unless it's one that starts it
    public async Task WaitUntilCarriedOutAfterStopAsync()
    {
        if (_call != LifecycleCall.Reconnect)
        {
            await WaitUntilCarriedOutAsync();
            return;
        }

        await WaitUntilReturnedAsync();
        await AsyncTestingUtil.WaitAsync(() => _connectionsCount > _previousConnectionsCount, Timeout);
        _connectionsCount.ShouldBe(_previousConnectionsCount + 1);

        // Leaves a start made by mistake the time to run
        await Task.Delay(100);
        _consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
        _consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }

    // Starts consuming again, unless the call does it already
    public async Task ResumeAsync()
    {
        switch (_call)
        {
            case LifecycleCall.Stop:
            case LifecycleCall.StopWithoutWaiting:
                await _consumer.StartAsync().AsTask().WaitAsync(Timeout);
                break;
            case LifecycleCall.Disconnect:
                await _consumer.Client.ConnectAsync().AsTask().WaitAsync(Timeout);
                break;
        }
    }

    private bool IsStartedAgain()
    {
        IEnumerable<ConsumerStatus> statuses = _consumer.StatusInfo.History
            .Skip(_previousStatusChangesCount)
            .Select(change => change.Status);

        return statuses.SkipWhile(status => status != ConsumerStatus.Stopped).Any(status => status != ConsumerStatus.Stopped);
    }
}
