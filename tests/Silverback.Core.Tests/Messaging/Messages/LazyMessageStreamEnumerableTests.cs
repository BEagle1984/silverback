// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Messages;

public class LazyMessageStreamEnumerableTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void SignalCreated_ShouldNotSignalCreation_WhenStreamNotCreated()
    {
        using LazyMessageStreamEnumerable<int> lazyStream = new();

        lazyStream.SignalCreated();

        lazyStream.WaitUntilCreatedAsync().IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotDetachStream_WhenNoCallbackIsSpecified()
    {
        using LazyMessageStreamEnumerable<int> lazyStream = new();
        MessageStreamEnumerable<int> stream = (MessageStreamEnumerable<int>)lazyStream.GetOrCreateStream();

        lazyStream.NotifySubscriberCompleted(false, false);

        lazyStream.HasSubscriberReturned.ShouldBeTrue();

        // The push to a detached stream would be acknowledged right away
        Task pushTask = stream.PushAsync(1);

        pushTask.IsCompleted.ShouldBeFalse();

        lazyStream.Abort();
        Exception? exception = await Record.ExceptionAsync(() => pushTask.WaitAsync(Timeout));
        exception.ShouldBeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public void NotifySubscriberCompleted_ShouldDetachStream_WhenCallbackReturnsTrue()
    {
        using LazyMessageStreamEnumerable<int> lazyStream = new(onSubscriberCompleted: (_, _) => true);
        MessageStreamEnumerable<int> stream = (MessageStreamEnumerable<int>)lazyStream.GetOrCreateStream();

        lazyStream.NotifySubscriberCompleted(false, false);

        stream.PushAsync(1).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public async Task Dispose_ShouldDisposeStream()
    {
        LazyMessageStreamEnumerable<int> lazyStream = new();
        MessageStreamEnumerable<int> stream = (MessageStreamEnumerable<int>)lazyStream.GetOrCreateStream();

        lazyStream.Dispose();

        await Should.ThrowAsync<ObjectDisposedException>(() => stream.PushAsync(1));
        Should.Throw<ObjectDisposedException>(lazyStream.GetOrCreateStream);
    }

    [Fact]
    public void Dispose_ShouldPreventStreamCreation_WhenStreamNotCreated()
    {
        LazyMessageStreamEnumerable<int> lazyStream = new();

        lazyStream.Dispose();

        Should.Throw<ObjectDisposedException>(lazyStream.GetOrCreateStream);
    }

    [Fact]
    public void Dispose_ShouldNotThrow_WhenCalledTwice()
    {
        LazyMessageStreamEnumerable<int> lazyStream = new();
        lazyStream.GetOrCreateStream();

        lazyStream.Dispose();
        Exception? exception = Record.Exception(lazyStream.Dispose);

        exception.ShouldBeNull();
    }
}
