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

    [Fact]
    public async Task RunAsync_ShouldNotFlowExecutionContext()
    {
        AsyncLocal<string?> ambientValue = new() { Value = "caller" };
        using Activity activity = new Activity("caller").Start();
        string? detachedValue = "not executed";
        Activity? detachedActivity = activity;

        await DetachedTask.RunAsync(() =>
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

    [Fact]
    public async Task RunAsync_ShouldReturnTaskOfFunction()
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task task = DetachedTask.RunAsync(() => completion.Task);

        task.IsCompleted.ShouldBeFalse();

        completion.SetException(new InvalidOperationException("test"));

        await Should.ThrowAsync<InvalidOperationException>(task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task RunAsync_ShouldNotThrow_WhenFlowIsAlreadySuppressed()
    {
        bool isExecuted = false;
        Task task;

        using (ExecutionContext.SuppressFlow())
        {
            task = DetachedTask.RunAsync(() =>
            {
                isExecuted = true;

                return Task.CompletedTask;
            });
            ExecutionContext.IsFlowSuppressed().ShouldBeTrue();
        }

        await task.WaitAsync(Timeout);
        isExecuted.ShouldBeTrue();
    }
}
