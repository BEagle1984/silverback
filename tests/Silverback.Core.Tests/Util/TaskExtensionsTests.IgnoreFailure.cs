// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Util;

public partial class TaskExtensionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IgnoreFailure_ShouldPreventUnobservedTaskException(bool isIgnored)
    {
        string message = Guid.NewGuid().ToString();
        ConcurrentBag<string> unobservedMessages = [];
        void OnUnobservedException(object? sender, UnobservedTaskExceptionEventArgs args) =>
            args.Exception.InnerExceptions.Select(exception => exception.Message).ForEach(unobservedMessages.Add);

        TaskScheduler.UnobservedTaskException += OnUnobservedException;

        try
        {
            FailTask(message, isIgnored);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedException;
        }

        unobservedMessages.Contains(message).ShouldBe(!isIgnored);

        // Not inlined, for the task not to be kept alive
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void FailTask(string message, bool isIgnored)
        {
            TaskCompletionSource completion = new();

            if (isIgnored)
                completion.Task.IgnoreFailure();

            completion.SetException(new InvalidOperationException(message));
        }
    }

    [Fact]
    public async Task IgnoreFailure_ShouldNotHideFailureFromAwaitingCode()
    {
        Task task = Task.FromException(new InvalidOperationException("test"));

        task.IgnoreFailure();

        await Should.ThrowAsync<InvalidOperationException>(task);
    }
}
