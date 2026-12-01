// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Tests.Types;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Util;

[SuppressMessage("Style", "IDE0059:Unnecessary assignment of a value", Justification = "False positives")]
public partial class TaskExtensionsTests
{
    [Fact]
    public async Task CancelOnException_ShouldCancelTasksAtFirstException()
    {
        bool success = false;

        using CancellationTokenSource cancellationTokenSource = new();

        Task task1 = SuccessTask(cancellationTokenSource.Token);
        Task task2 = FailingTask(cancellationTokenSource.Token).CancelOnExceptionAsync(cancellationTokenSource);

        Func<Task> act = () => Task.WhenAll(task1, task2);

        await act.ShouldThrowAsync<TestException>();
        success.ShouldBeFalse();

        async Task SuccessTask(CancellationToken cancellationToken)
        {
            await Task.Delay(5000, cancellationToken);
            success = true;
        }

        static async Task FailingTask(CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            throw new TestException();
        }
    }

    [Fact]
    public async Task CancelOnException_ShouldCancelTasksWithReturnValueAtFirstException()
    {
        bool success = false;

        using CancellationTokenSource cts = new();

        Task<int> task1 = SuccessTask(cts.Token);
        Task<int> task2 = FailingTask(cts.Token).CancelOnExceptionAsync(cts);

        Func<Task> act = () => Task.WhenAll(task1, task2);

        await act.ShouldThrowAsync<TestException>();
        success.ShouldBeFalse();

        async Task<int> SuccessTask(CancellationToken cancellationToken)
        {
            await Task.Delay(5000, cancellationToken);
            success = true;
            return 1;
        }

        static async Task<int> FailingTask(CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            throw new TestException();
        }
    }

    [Fact]
    public async Task CancelOnException_ShouldReturnResultWithoutCanceling_WhenTaskSucceeds()
    {
        using CancellationTokenSource cancellationTokenSource = new();

        int result = await Task.FromResult(42).CancelOnExceptionAsync(cancellationTokenSource);

        result.ShouldBe(42);
        cancellationTokenSource.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelOnException_ShouldRethrow_WhenCancellationTokenSourceIsDisposedBeforeException()
    {
        TaskCompletionSource taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource cancellationTokenSource = new();

        Task task = taskCompletionSource.Task.CancelOnExceptionAsync(cancellationTokenSource);
        cancellationTokenSource.Dispose();
        taskCompletionSource.SetException(new TestException());

        Func<Task> act = () => task.WaitAsync(TimeSpan.FromSeconds(10));

        await act.ShouldThrowAsync<TestException>();
    }

    [Fact]
    public async Task CancelOnException_ShouldRethrowWithReturnValue_WhenCancellationTokenSourceIsDisposedBeforeException()
    {
        TaskCompletionSource<int> taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource cancellationTokenSource = new();

        Task<int> task = taskCompletionSource.Task.CancelOnExceptionAsync(cancellationTokenSource);
        cancellationTokenSource.Dispose();
        taskCompletionSource.SetException(new TestException());

        Func<Task> act = () => task.WaitAsync(TimeSpan.FromSeconds(10));

        await act.ShouldThrowAsync<TestException>();
    }
}
