// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Util;

public class DetachedTaskTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncAndRunOnDedicatedThreadAsync_ShouldNotFlowExecutionContext(bool isDedicatedThread)
    {
        AsyncLocal<string?> ambientValue = new() { Value = "caller" };
        using Activity activity = new Activity("caller").Start();
        string? detachedValue = "not executed";
        Activity? detachedActivity = activity;

        await RunAsync(isDedicatedThread, () =>
        {
            detachedValue = ambientValue.Value;
            detachedActivity = Activity.Current;

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        detachedValue.ShouldBeNull();
        detachedActivity.ShouldBeNull();
        ambientValue.Value.ShouldBe("caller");
        Activity.Current.ShouldBe(activity);
        ExecutionContext.IsFlowSuppressed().ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncAndRunOnDedicatedThreadAsync_ShouldReturnTaskOfFunction(bool isDedicatedThread)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task task = RunAsync(isDedicatedThread, () => completion.Task);

        task.IsCompleted.ShouldBeFalse();

        completion.SetException(new InvalidOperationException("test"));

        await Should.ThrowAsync<InvalidOperationException>(task.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsyncAndRunOnDedicatedThreadAsync_ShouldNotThrow_WhenFlowIsAlreadySuppressed(bool isDedicatedThread)
    {
        bool isExecuted = false;
        Task task;

        using (ExecutionContext.SuppressFlow())
        {
            task = RunAsync(isDedicatedThread, () =>
            {
                isExecuted = true;

                return Task.CompletedTask;
            });
            ExecutionContext.IsFlowSuppressed().ShouldBeTrue();
        }

        await task.WaitAsync(Timeout);
        isExecuted.ShouldBeTrue();
    }

    [Fact]
    public async Task RunOnDedicatedThreadAsync_ShouldNotUseThreadPool()
    {
        bool? isThreadPoolThread = null;

        await DetachedTask.RunOnDedicatedThreadAsync(() =>
        {
            isThreadPoolThread = Thread.CurrentThread.IsThreadPoolThread;

            return Task.CompletedTask;
        }).WaitAsync(Timeout);

        isThreadPoolThread.ShouldBe(false);
    }

    private static Task RunAsync(bool isDedicatedThread, Func<Task> function) =>
        isDedicatedThread ? DetachedTask.RunOnDedicatedThreadAsync(function) : DetachedTask.RunAsync(function);
}
