// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Messages;

public class MessageStreamProviderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private interface IEvent : IMessage;

    [Fact]
    public async Task PushAsync_ShouldRelayToMatchingStreams()
    {
        MessageStreamProvider<IMessage> provider = new();

        List<IEvent> eventsList = [];
        List<TestEventOne> testEventOnesList = [];

        IMessageStreamEnumerable<IEvent> eventsStream = provider.CreateStream<IEvent>();
        IMessageStreamEnumerable<TestEventOne> testEventOneStream = provider.CreateStream<TestEventOne>();

        Task<List<IEvent>> task1 = Task.Run(() => eventsList = [.. eventsStream]);
        Task<List<TestEventOne>> task2 = Task.Run(() => testEventOnesList = [.. testEventOneStream.ToList()]);

        await provider.PushAsync(new TestEventOne());
        await provider.PushAsync(new TestEventTwo());
        await provider.PushAsync(new TestCommandOne(), false);

        await provider.CompleteAsync(); // Implicitly tests that the Complete call is also propagated

        await Task.WhenAll(task1, task2);

        eventsList.Count.ShouldBe(2);
        eventsList[0].ShouldBeOfType<TestEventOne>();
        eventsList[1].ShouldBeOfType<TestEventTwo>();

        testEventOnesList.Count.ShouldBe(1);
        testEventOnesList[0].ShouldBeOfType<TestEventOne>();
    }

    [Fact]
    public async Task PushAsync_ShouldReturnAfterMessagesProcessed()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<IEvent> stream = provider.CreateStream<IEvent>();

        bool processed = false;

        Task enumerationTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            using IEnumerator<IEvent> enumerator = stream.GetEnumerator();
            enumerator.MoveNext();
            await Task.Delay(50);
            processed = true;
            using IEnumerator<IEvent> enumerator2 = stream.GetEnumerator();
            enumerator2.MoveNext();
        });

        await provider.PushAsync(new TestEventOne());

        processed.ShouldBeTrue();

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);
        await enumerationTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task PushAsync_ShouldThrow_WhenNoMatchingStream()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<TestEventOne> stream = provider.CreateStream<TestEventOne>();

        Task enumerationTask = Task.Run(() => stream.ToList());

        await provider.PushAsync(new TestEventOne());
        Func<Task> act = () => provider.PushAsync(new TestEventTwo());

        await act.ShouldThrowAsync<UnhandledMessageException>();

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);
        await enumerationTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task PushAsync_ShouldNotThrow_WhenNoMatchingStreamButExceptionDisabled()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<TestEventOne> stream = provider.CreateStream<TestEventOne>();

        Task enumerationTask = Task.Run(() => stream.ToList());

        await provider.PushAsync(new TestEventOne());
        Func<Task> act = () => provider.PushAsync(new TestEventTwo(), false);

        await act.ShouldNotThrowAsync();

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);
        await enumerationTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task PushAsync_ShouldRelayEnvelope()
    {
        MessageStreamProvider<TestEnvelope> provider = new();
        IMessageStreamEnumerable<TestEnvelope> stream = provider.CreateStream<TestEnvelope>();

        List<TestEnvelope>? envelopes = null;

        Task<List<TestEnvelope>> task = Task.Run(() => envelopes = [.. stream]);

        await provider.PushAsync(new TestEnvelope(new TestEventOne()));
        await provider.PushAsync(new TestEnvelope(new TestEventTwo()));
        await provider.PushAsync(new TestEnvelope(new TestCommandOne()));

        await provider.CompleteAsync(); // Implicitly tests that the Complete call is also propagated

        await task;

        envelopes.ShouldNotBeNull();
        envelopes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task PushAsync_ShouldUnwrapEnvelope()
    {
        MessageStreamProvider<TestEnvelope> provider = new();
        IMessageStreamEnumerable<IEvent> eventsStream = provider.CreateStream<IEvent>();
        IMessageStreamEnumerable<TestEventOne> testEventOnesStream = provider.CreateStream<TestEventOne>();

        List<IEvent> eventsList = [];
        List<TestEventOne> testEventOnesList = [];

        Task<List<IEvent>> task1 = Task.Run(() => eventsList = [.. eventsStream]);
        Task<List<TestEventOne>> task2 = Task.Run(() => testEventOnesList = [.. testEventOnesStream]);

        await provider.PushAsync(new TestEnvelope(new TestEventOne()), false);
        await provider.PushAsync(new TestEnvelope(new TestEventTwo()), false);
        await provider.PushAsync(new TestEnvelope(new TestCommandOne()), false);

        await provider.CompleteAsync(); // Implicitly tests that the Complete call is also propagated

        await Task.WhenAll(task1, task2);

        eventsList.Count.ShouldBe(2);
        eventsList[0].ShouldBeOfType<TestEventOne>();
        eventsList[1].ShouldBeOfType<TestEventTwo>();

        testEventOnesList.Count.ShouldBe(1);
        testEventOnesList[0].ShouldBeOfType<TestEventOne>();
    }

    [Fact]
    public async Task PushAsync_ShouldThrow_WhenEnvelopeNoMatchingStream()
    {
        MessageStreamProvider<IEnvelope> provider = new();
        IMessageStreamEnumerable<TestEventOne> stream = provider.CreateStream<TestEventOne>();

        Task enumerationTask = Task.Run(() => stream.ToList());

        await provider.PushAsync(new TestEnvelope(new TestEventOne()));
        Func<Task> act = () => provider.PushAsync(new TestEnvelope(new TestEventTwo()));

        await act.ShouldThrowAsync<UnhandledMessageException>();

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);
        await enumerationTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task PushAsync_ShouldHandleBackpressureWhileEnumeratingStream()
    {
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();
        using IEnumerator<int> enumerator = stream.GetEnumerator();

        Task<int> pushTask1 = provider.PushAsync(1);
        Task<int> pushTask2 = provider.PushAsync(2);
        Task<int> pushTask3 = provider.PushAsync(3);

        enumerator.MoveNext();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        enumerator.MoveNext();

        await AsyncTestingUtil.WaitAsync(() => pushTask1.IsCompleted);
        pushTask1.IsCompleted.ShouldBeTrue();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();
        pushTask3.IsCompleted.ShouldBeFalse();

        enumerator.MoveNext();

        await AsyncTestingUtil.WaitAsync(() => pushTask2.IsCompleted);
        pushTask2.IsCompleted.ShouldBeTrue();
        pushTask3.IsCompleted.ShouldBeFalse();

        await AbortAndWaitForPendingPushAsync(provider, pushTask3);
    }

    [Fact]
    public async Task PushAsync_ShouldHandleBackpressureWhileAsyncEnumeratingStream()
    {
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();
        await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();

        Task<int> pushTask1 = provider.PushAsync(1);
        Task<int> pushTask2 = provider.PushAsync(2);
        Task<int> pushTask3 = provider.PushAsync(3);

        await enumerator.MoveNextAsync();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        await enumerator.MoveNextAsync();

        await AsyncTestingUtil.WaitAsync(() => pushTask1.IsCompleted);
        pushTask1.IsCompleted.ShouldBeTrue();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();
        pushTask3.IsCompleted.ShouldBeFalse();

        await enumerator.MoveNextAsync();

        await AsyncTestingUtil.WaitAsync(() => pushTask2.IsCompleted);
        pushTask2.IsCompleted.ShouldBeTrue();
        pushTask3.IsCompleted.ShouldBeFalse();

        await AbortAndWaitForPendingPushAsync(provider, pushTask3);
    }

    [Fact]
    public async Task PushAsync_ShouldHandleBackpressureWhileEnumeratingMultipleStreams()
    {
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream1 = provider.CreateStream<int>();
        IMessageStreamEnumerable<int> stream2 = provider.CreateStream<int>();
        using IEnumerator<int> enumerator1 = stream1.GetEnumerator();
        using IEnumerator<int> enumerator2 = stream2.GetEnumerator();

        Task<int> pushTask1 = provider.PushAsync(1);
        Task<int> pushTask2 = provider.PushAsync(2);
        Task<int> pushTask3 = provider.PushAsync(3);

        enumerator1.MoveNext();
        enumerator2.MoveNext();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        enumerator1.MoveNext();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        enumerator2.MoveNext();

        await AsyncTestingUtil.WaitAsync(() => pushTask1.IsCompleted);
        pushTask1.IsCompleted.ShouldBeTrue();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();

        enumerator1.MoveNext();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();

        enumerator2.MoveNext();

        await AsyncTestingUtil.WaitAsync(() => pushTask2.IsCompleted);
        pushTask2.IsCompleted.ShouldBeTrue();

        await AbortAndWaitForPendingPushAsync(provider, pushTask3);
    }

    [Fact]
    public async Task PushAsync_ShouldHandleBackpressureWhileAsyncEnumeratingMultipleStreams_BackpressureIsHandled()
    {
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream1 = provider.CreateStream<int>();
        IMessageStreamEnumerable<int> stream2 = provider.CreateStream<int>();
        await using IAsyncEnumerator<int> enumerator1 = stream1.GetAsyncEnumerator();
        await using IAsyncEnumerator<int> enumerator2 = stream2.GetAsyncEnumerator();

        Task<int> pushTask1 = provider.PushAsync(1);
        Task<int> pushTask2 = provider.PushAsync(2);
        Task<int> pushTask3 = provider.PushAsync(3);

        await enumerator1.MoveNextAsync();
        await enumerator2.MoveNextAsync();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        await enumerator1.MoveNextAsync();

        await Task.Delay(100);
        pushTask1.IsCompleted.ShouldBeFalse();

        await enumerator2.MoveNextAsync();

        await AsyncTestingUtil.WaitAsync(() => pushTask1.IsCompleted);
        pushTask1.IsCompleted.ShouldBeTrue();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();

        await enumerator1.MoveNextAsync();

        await Task.Delay(100);
        pushTask2.IsCompleted.ShouldBeFalse();

        await enumerator2.MoveNextAsync();

        await AsyncTestingUtil.WaitAsync(() => pushTask2.IsCompleted);
        pushTask2.IsCompleted.ShouldBeTrue();

        await AbortAndWaitForPendingPushAsync(provider, pushTask3);
    }

    [Fact]
    public async Task CompleteAsync_ShouldCompleteEnumeration()
    {
        int? count = null;
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();

        Task enumerationTask = Task.Run(() =>
        {
            count = stream.Count();
        });

        await provider.PushAsync(1);
        await provider.PushAsync(2);
        await provider.PushAsync(3);

        count.ShouldBeNull();

        await provider.CompleteAsync();
        await enumerationTask;

        count.ShouldBe(3);
    }

    [Fact]
    public async Task CompleteAsync_ShouldCompleteAsyncEnumeration()
    {
        int? count = null;
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();

        Task enumerationTask = Task.Run(async () =>
        {
            count = await stream.CountAsync();
        });

        await provider.PushAsync(1);
        await provider.PushAsync(2);
        await provider.PushAsync(3);

        count.ShouldBeNull();

        await provider.CompleteAsync();
        await enumerationTask;

        count.ShouldBe(3);
    }

    [Fact]
    public async Task CompleteAsync_ShouldWaitUntilMessageIsDeliveredToAllStreams_WhenCalledWhilePushing()
    {
        using ManualResetEventSlim filterEntered = new();
        using ManualResetEventSlim continuePush = new(true);
        MessageStreamProvider<IMessage> provider = new();
        List<TestEventOne> messages1 = [];
        List<IEvent> messages2 = [];
        Task subscriberTask1 = EnumerateAsync(provider.CreateLazyStream<TestEventOne>(), messages1);
        Task subscriberTask2 = EnumerateAsync(
            provider.CreateLazyStream<IEvent>([new BlockingMessageFilter(filterEntered, continuePush)]),
            messages2);
        TestEventOne message1 = new();
        TestEventOne message2 = new();
        await provider.PushAsync(message1).WaitAsync(Timeout);

        // The message is delivered to the 1st stream, then the push is blocked by the filter of the 2nd stream
        filterEntered.Reset();
        continuePush.Reset();
        Task<int> pushTask = Task.Run(() => provider.PushAsync(message2));
        Task completeTask;

        try
        {
            filterEntered.Wait(Timeout).ShouldBeTrue();
            completeTask = provider.CompleteAsync().AsTask();

            // The 2nd stream isn't completed before the message is delivered to it: it would refuse the message, which the 1st subscriber
            // is processing
            await Task.WhenAny(subscriberTask2, Task.Delay(100));
            subscriberTask2.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            continuePush.Set();
        }

        (await pushTask.WaitAsync(Timeout)).ShouldBe(2);
        await completeTask.WaitAsync(Timeout);
        await Task.WhenAll(subscriberTask1, subscriberTask2).WaitAsync(Timeout);
        messages1.ShouldBe([message1, message2]);
        messages2.ShouldBe([message1, message2]);
    }

    [Fact]
    public async Task Abort_ShouldAbortEnumeration()
    {
        int? count = null;
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();

        Task enumerationTask = Task.Run(() =>
        {
            count = stream.Count();
        });

        await provider.PushAsync(1);
        await provider.PushAsync(2);
        await provider.PushAsync(3);

        count.ShouldBeNull();

        provider.Abort();

        await AsyncTestingUtil.WaitAsync(() => enumerationTask.IsCompleted);

        count.ShouldBeNull();
        enumerationTask.Status.ShouldBe(TaskStatus.Faulted);
    }

    [Fact]
    public async Task Abort_ShouldCancelPendingAdd()
    {
        int? count = null;
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();

        Task enumerationTask = Task.Run(() =>
        {
            count = stream.Count();
        });

        await provider.PushAsync(1);
        await provider.PushAsync(2);
        await provider.PushAsync(3);

        count.ShouldBeNull();

        provider.Abort();

        await AsyncTestingUtil.WaitAsync(() => enumerationTask.IsCompleted);

        count.ShouldBeNull();
        enumerationTask.Status.ShouldBe(TaskStatus.Faulted);
    }

    [Fact]
    public async Task Abort_ShouldAbortAsyncEnumeration()
    {
        int? count = null;
        MessageStreamProvider<int> provider = new();
        IMessageStreamEnumerable<int> stream = provider.CreateStream<int>();

        Task enumerationTask = Task.Run(async () =>
        {
            count = await stream.CountAsync();
        });

        await provider.PushAsync(1);
        await provider.PushAsync(2);
        await provider.PushAsync(3);

        count.ShouldBeNull();

        provider.Abort();

        await AsyncTestingUtil.WaitAsync(() => enumerationTask.IsCompleted);

        count.ShouldBeNull();
        enumerationTask.Status.ShouldBe(TaskStatus.Canceled);
    }

    [Fact]
    public async Task CreateLazyStream_ShouldCreateStream_WhenMatchingMessagePushed()
    {
        MessageStreamProvider<IEvent> provider = new();
        ILazyMessageStreamEnumerable<TestEventTwo> lazyStream = provider.CreateLazyStream<TestEventTwo>();
        List<TestEventTwo> receivedTwos = [];
        bool completed = false;

        Task.Run(async () =>
        {
            await lazyStream.WaitUntilCreatedAsync();
            await foreach (TestEventTwo message in lazyStream.Stream!)
            {
                receivedTwos.Add(message);
            }

            completed = true;
        }).FireAndForget();

        Task createStreamTask = lazyStream.WaitUntilCreatedAsync();

        await provider.PushAsync(new TestEventOne(), false);
        await provider.PushAsync(new TestEventOne(), false);

        createStreamTask.Status.ShouldNotBe(TaskStatus.RanToCompletion);
        lazyStream.Stream.ShouldBeNull();

        await provider.PushAsync(new TestEventTwo());

        createStreamTask.Status.ShouldBe(TaskStatus.RanToCompletion);
        lazyStream.Stream.ShouldBeOfType<MessageStreamEnumerable<TestEventTwo>>();

        await provider.PushAsync(new TestEventTwo());

        receivedTwos.Count.ShouldBe(2);

        await provider.CompleteAsync();

        await AsyncTestingUtil.WaitAsync(() => completed);
        completed.ShouldBeTrue();
    }

    [Fact]
    public void CreateLazyStream_ShouldReturnNewInstance_WhenCalledTwiceForSameType()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<IEvent> stream1 = provider.CreateLazyStream<IEvent>();
        ILazyMessageStreamEnumerable<IEvent> stream2 = provider.CreateLazyStream<IEvent>();

        stream2.ShouldNotBeSameAs(stream1);
    }

    [Fact]
    public void CreateLazyStream_ShouldReturnEquivalentInstance_WhenGenericAndNonGenericVersionsAreUsed()
    {
        MessageStreamProvider<IMessage> provider = new();

        ILazyMessageStreamEnumerable<IEvent> stream1 = provider.CreateLazyStream<IEvent>();
        ILazyMessageStreamEnumerable<object> stream2 = provider.CreateLazyStream<IEvent>();

        stream2.ShouldBeOfType(stream1.GetType());
    }

    [Fact]
    public async Task PushAsync_ShouldBeCanceled_WhenProviderAbortedBeforeLazyStreamCreation()
    {
        using ManualResetEventSlim filterEntered = new();
        using ManualResetEventSlim continuePush = new();
        MessageStreamProvider<IMessage> provider = new();
        provider.CreateLazyStream<TestEventOne>([new BlockingMessageFilter(filterEntered, continuePush)]);

        Task<int> pushTask = Task.Run(() => provider.PushAsync(new TestEventOne()));

        try
        {
            filterEntered.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            provider.Abort();
        }
        finally
        {
            continuePush.Set();
        }

        Func<Task> act = async () => await pushTask;
        await act.ShouldThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PushAsync_ShouldDeliverMessage_WhenProviderCompletedWhileCreatingLazyStream()
    {
        using ManualResetEventSlim filterEntered = new();
        using ManualResetEventSlim continuePush = new();
        MessageStreamProvider<IMessage> provider = new();
        List<TestEventOne> messages = [];
        Task subscriberTask = EnumerateAsync(
            provider.CreateLazyStream<TestEventOne>([new BlockingMessageFilter(filterEntered, continuePush)]),
            messages);
        TestEventOne message = new();

        Task<int> pushTask = Task.Run(() => provider.PushAsync(message));
        Task completeTask;

        try
        {
            // The completion waits for the message to be delivered, creating the stream
            filterEntered.Wait(Timeout).ShouldBeTrue();
            completeTask = provider.CompleteAsync().AsTask();
            await Task.WhenAny(completeTask, Task.Delay(100));
            completeTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            continuePush.Set();
        }

        (await pushTask.WaitAsync(Timeout)).ShouldBe(1);
        await completeTask.WaitAsync(Timeout);
        await subscriberTask.WaitAsync(Timeout);
        messages.ShouldBe([message]);
    }

    [Fact]
    public async Task PushAsync_ShouldSignalStreamsCreation_WhenAllStreamsOfMessageAreCreated()
    {
        using ManualResetEventSlim filterEntered = new();
        using ManualResetEventSlim continuePush = new();
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream1 = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<IEvent> lazyStream2 = provider.CreateLazyStream<IEvent>([new BlockingMessageFilter(filterEntered, continuePush)]);

        Task<int> pushTask = Task.Run(() => provider.PushAsync(new TestEventOne()));

        try
        {
            filterEntered.Wait(Timeout).ShouldBeTrue();

            // The 1st stream is created, but its subscriber isn't invoked until the 2nd stream is created as well
            lazyStream1.Stream.ShouldNotBeNull();
            lazyStream1.WaitUntilCreatedAsync().IsCompleted.ShouldBeFalse();
        }
        finally
        {
            continuePush.Set();
        }

        await lazyStream1.WaitUntilCreatedAsync().WaitAsync(Timeout);
        await lazyStream2.WaitUntilCreatedAsync().WaitAsync(Timeout);
        lazyStream2.Stream.ShouldNotBeNull();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
    }

    [Fact]
    public async Task PushAsync_ShouldSignalCreatedStreams_WhenPushFailsBeforeCreatingAllStreams()
    {
        using ManualResetEventSlim filterEntered = new();
        using ManualResetEventSlim continuePush = new();
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream1 = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<IEvent> lazyStream2 = provider.CreateLazyStream<IEvent>([new BlockingMessageFilter(filterEntered, continuePush)]);

        Task<int> pushTask = Task.Run(() => provider.PushAsync(new TestEventOne()));

        try
        {
            // The abort cancels the creation of the 2nd stream, which makes the push fail
            filterEntered.Wait(Timeout).ShouldBeTrue();
            provider.Abort();
        }
        finally
        {
            continuePush.Set();
        }

        await Should.ThrowAsync<OperationCanceledException>(pushTask.WaitAsync(Timeout));

        // The subscriber of the 1st stream is invoked anyway, receiving the aborted stream, and isn't left waiting
        await lazyStream1.WaitUntilCreatedAsync().WaitAsync(Timeout);
        await Should.ThrowAsync<OperationCanceledException>(lazyStream2.WaitUntilCreatedAsync().WaitAsync(Timeout));
    }

    [Fact]
    public async Task PushAsync_ShouldRefuseMessage_WhenStreamsAreBeingCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task<int> pendingPushTask = provider.PushAsync(new TestEventOne());
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream.ShouldNotBeNull().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        // The completion waits for the subscriber to pull the next message, while the further messages are refused right away
        Task completeTask = provider.CompleteAsync().AsTask();
        await Should.ThrowAsync<OperationCanceledException>(provider.PushAsync(new TestEventOne()).WaitAsync(Timeout));

        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
        (await pendingPushTask.WaitAsync(Timeout)).ShouldBe(1);
        await completeTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task SubscribersReturnedTask_ShouldComplete_WhenSubscribersOfAllCreatedStreamsReturned()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream1 = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream2 = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();

        Task pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream1).NotifySubscriberCompleted(false, false);
        bool isCompletedBeforeAllReturned = provider.SubscribersReturnedTask.IsCompleted;
        ((ILazyMessageStreamEnumerable)lazyStream2).NotifySubscriberCompleted(false, false);

        isCompletedBeforeAllReturned.ShouldBeFalse();
        await provider.SubscribersReturnedTask.WaitAsync(Timeout);
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
    }

    [Fact]
    public async Task SubscribersReturnedTask_ShouldNotComplete_WhenSubscriberThrew()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();

        Task pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(true, false);
        bool isCompleted = provider.SubscribersReturnedTask.IsCompleted;
        await AbortAndWaitForPendingPushAsync(provider, pushTask);

        isCompleted.ShouldBeFalse();
    }

    [Fact]
    public void SubscribersReturnedTask_ShouldNotComplete_WhenNoStreamCreated()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndedTask_ShouldComplete_WhenCompletedOrAborted(bool isAborted)
    {
        MessageStreamProvider<IMessage> provider = new();
        provider.EndedTask.IsCompleted.ShouldBeFalse();

        if (isAborted)
            provider.Abort();
        else
            await provider.CompleteAsync();

        await provider.EndedTask.WaitAsync(Timeout);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldAcknowledgeReceivedMessageAndDetachStream_WhenOtherSubscriberIsEnumerating()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task otherSubscriberTask = EnumerateAsync(provider.CreateLazyStream<TestEventTwo>());
        await provider.PushAsync(new TestEventTwo()).WaitAsync(Timeout);

        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream!.GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        (await pushTask.WaitAsync(Timeout)).ShouldBe(1);

        // The next messages are acknowledged without being received, while the other subscriber keeps receiving them
        (await provider.PushAsync(new TestEventOne()).WaitAsync(Timeout)).ShouldBe(1);
        (await provider.PushAsync(new TestEventTwo()).WaitAsync(Timeout)).ShouldBe(1);
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();

        provider.Abort();
        await ShouldBeCanceledAsync(otherSubscriberTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldAcknowledgeMessageNotReceived_WhenOtherSubscriberIsEnumerating()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task otherSubscriberTask = EnumerateAsync(provider.CreateLazyStream<TestEventTwo>());
        await provider.PushAsync(new TestEventTwo()).WaitAsync(Timeout);

        Task<int> firstPushTask = provider.PushAsync(new TestEventOne());
        using CancellationTokenSource cancellationTokenSource = new();
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream!.GetAsyncEnumerator(cancellationTokenSource.Token);
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        // The subscriber stops waiting for the next message, then returns once it's pushed
        await cancellationTokenSource.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout));
        await firstPushTask.WaitAsync(Timeout);
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        await Task.WhenAny(pushTask, Task.Delay(100));
        pushTask.IsCompleted.ShouldBeFalse();

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        (await pushTask.WaitAsync(Timeout)).ShouldBe(1);
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();

        provider.Abort();
        await ShouldBeCanceledAsync(otherSubscriberTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotCompletePush_WhenOtherSubscriberIsStillProcessingMessage()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<IEvent> otherLazyStream = provider.CreateLazyStream<IEvent>();

        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream!.GetAsyncEnumerator();
        await using IAsyncEnumerator<IEvent> otherEnumerator = otherLazyStream.Stream!.GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();
        (await otherEnumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        // The detached stream acknowledges the message, but the other subscriber is still processing it
        await Task.WhenAny(pushTask, Task.Delay(100));
        pushTask.IsCompleted.ShouldBeFalse();

        Task<bool> otherMoveNextTask = otherEnumerator.MoveNextAsync().AsTask();
        (await pushTask.WaitAsync(Timeout)).ShouldBe(2);

        provider.Abort();
        await ShouldBeCanceledAsync(otherMoveNextTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldCompleteSubscribersReturnedTask_WhenLastEnumeratingSubscriberReturns()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream1 = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventTwo> lazyStream2 = provider.CreateLazyStream<TestEventTwo>();
        Task<int> pushTask2 = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask1 = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream1).NotifySubscriberCompleted(false, false);

        // The subscriber was invoked for the first message, which is acknowledged without being received
        (await pushTask1.WaitAsync(Timeout)).ShouldBe(1);
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();

        ((ILazyMessageStreamEnumerable)lazyStream2).NotifySubscriberCompleted(false, false);

        // No subscriber is enumerating anymore: the pending push is left to the abort
        await provider.SubscribersReturnedTask.WaitAsync(Timeout);
        pushTask2.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask2);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotDetachStream_WhenDetachDisabled()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        await Task.WhenAny(pushTask, Task.Delay(100));
        pushTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldCompleteSubscribersReturnedTask_WhenCanceledWhileOtherSubscriberIsEnumerating()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, true);

        // The pending push is left to the abort, which ends the streams of all the subscribers
        await provider.SubscribersReturnedTask.WaitAsync(Timeout);
        pushTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotDetachStream_WhenOtherSubscriberThrew()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventTwo> otherLazyStream = provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)otherLazyStream).NotifySubscriberCompleted(true, false);

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        // The pending push is left to the abort caused by the failure
        await Task.WhenAny(pushTask, Task.Delay(100));
        pushTask.IsCompleted.ShouldBeFalse();
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldCompleteSubscribersReturnedTask_WhenThrewCancellationWhileOtherSubscriberIsEnumerating()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(true, true);

        // The pending push is left to the abort, which ends the streams of all the subscribers
        await provider.SubscribersReturnedTask.WaitAsync(Timeout);
        pushTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public Task NotifySubscriberCompleted_ShouldNotCompleteSubscribersReturnedTask_WhenSingleSubscriberThrewCancellation()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task<int> pushTask = provider.PushAsync(new TestEventOne());

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(true, true);

        // The pending push is left to the abort caused by the cancellation, as for a failure
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
        return AbortAndWaitForPendingPushAsync(provider, pushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotCompleteSubscribersReturnedTask_WhenThrewCancellationAfterOtherSubscriberFailed()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventTwo> otherLazyStream = provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)otherLazyStream).NotifySubscriberCompleted(true, false);

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(true, true);

        // The pending push is left to the abort caused by the failure, which applies the error policies
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotCompleteSubscribersReturnedTask_WhenReturnedBecauseCanceledAfterOtherSubscriberFailed()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventTwo> failedLazyStream = provider.CreateLazyStream<TestEventTwo>();
        provider.CreateLazyStream<TestCommandOne>();
        Task<int> otherPushTask = provider.PushAsync(new TestCommandOne());
        Task<int> failedPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)failedLazyStream).NotifySubscriberCompleted(true, false);

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, true);

        // The pending push is left to the abort caused by the failure, which applies the error policies
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(failedPushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotDetachStream_WhenOtherSubscriberThrewCancellation()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        ILazyMessageStreamEnumerable<TestEventTwo> canceledLazyStream = provider.CreateLazyStream<TestEventTwo>();
        provider.CreateLazyStream<TestCommandOne>();
        Task<int> otherPushTask = provider.PushAsync(new TestCommandOne());
        Task<int> canceledPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)canceledLazyStream).NotifySubscriberCompleted(true, true);
        await provider.SubscribersReturnedTask.WaitAsync(Timeout);

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        // The pending push is left to the abort, which ends the streams of all the subscribers
        await Task.WhenAny(pushTask, Task.Delay(100));
        pushTask.IsCompleted.ShouldBeFalse();
        await AbortAndWaitForPendingPushAsync(provider, pushTask);
        await ShouldBeCanceledAsync(canceledPushTask);
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task NotifySubscriberCompleted_ShouldNotCompleteSubscribersReturnedTask_WhenReturningAfterAbort()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        await AbortAndWaitForPendingPushAsync(provider, pushTask);

        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);

        // The streams are already aborted: the subscriber isn't detached and doesn't end the streams again
        provider.SubscribersReturnedTask.IsCompleted.ShouldBeFalse();
        await ShouldBeCanceledAsync(otherPushTask);
    }

    [Fact]
    public async Task Abort_ShouldAbortDetachedStream()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        provider.CreateLazyStream<TestEventTwo>();
        Task<int> otherPushTask = provider.PushAsync(new TestEventTwo());
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);
        await pushTask.WaitAsync(Timeout);

        await AbortAndWaitForPendingPushAsync(provider, otherPushTask);

        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream.ShouldNotBeNull().GetAsyncEnumerator();
        await Should.ThrowAsync<OperationCanceledException>(enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout));
    }

    [Fact]
    public async Task CompleteAsync_ShouldCompleteDetachedStream()
    {
        MessageStreamProvider<IMessage> provider = new(detachesReturningSubscribers: true);
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task otherSubscriberTask = EnumerateAsync(provider.CreateLazyStream<TestEventTwo>());
        await provider.PushAsync(new TestEventTwo()).WaitAsync(Timeout);
        Task<int> pushTask = provider.PushAsync(new TestEventOne());
        ((ILazyMessageStreamEnumerable)lazyStream).NotifySubscriberCompleted(false, false);
        await pushTask.WaitAsync(Timeout);

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);

        await otherSubscriberTask.WaitAsync(Timeout);
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream.ShouldNotBeNull().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
    }

    [Fact]
    public void CreateStream_ShouldReturnNewInstance_WhenCalledTwiceForSameType()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<IEvent> stream1 = provider.CreateStream<IEvent>();
        IMessageStreamEnumerable<IEvent> stream2 = provider.CreateStream<IEvent>();

        stream2.ShouldNotBeSameAs(stream1);
    }

    [Fact]
    [SuppressMessage("Usage", "CA2263:Prefer generic overload when type is known", Justification = "Testing the non-generic overload")]
    public void CreateStream_ShouldReturnEquivalentInstance_WhenGenericAndNonGenericVersionsAreUsed()
    {
        MessageStreamProvider<IMessage> provider = new();

        IMessageStreamEnumerable<IEvent> stream1 = provider.CreateStream<IEvent>();
        IMessageStreamEnumerable<object> stream2 = provider.CreateStream(typeof(IEvent));

        stream2.ShouldBeOfType(stream1.GetType());
    }

    [Fact]
    public void IsCompletedOrAborted_ShouldReturnFalse_WhenNotCompletedOrAborted()
    {
        MessageStreamProvider<IMessage> provider = new();

        provider.IsCompletedOrAborted.ShouldBeFalse();
    }

    [Fact]
    public void IsCompletedOrAborted_ShouldReturnTrue_WhenAborted()
    {
        MessageStreamProvider<IMessage> provider = new();

        provider.Abort();

        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task IsCompletedOrAborted_ShouldReturnTrue_WhenCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();

        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);

        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task Abort_ShouldThrow_WhenAlreadyCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();
        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);

        Action act = provider.Abort;

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe("The streams are already completed.");
    }

    [Fact]
    public async Task AbortIfPending_ShouldAbortEnumeration_WhenNotCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<IMessage> stream = provider.CreateStream<IMessage>();
        Task<List<IMessage>> enumerationTask = Task.Run(stream.ToList);

        provider.AbortIfPending();

        await ShouldBeCanceledAsync(enumerationTask);
        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task AbortIfPending_ShouldNotThrow_WhenAlreadyCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();
        IMessageStreamEnumerable<IMessage> stream = provider.CreateStream<IMessage>();
        Task<List<IMessage>> enumerationTask = Task.Run(stream.ToList);
        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);

        Exception? exception = Record.Exception(provider.AbortIfPending);

        exception.ShouldBeNull();
        (await enumerationTask.WaitAsync(Timeout)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AbortIfPending_ShouldNotThrow_WhenAlreadyCompletedAndDisposed()
    {
        MessageStreamProvider<IMessage> provider = new();
        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);
        provider.Dispose();

        Exception? exception = Record.Exception(provider.AbortIfPending);

        exception.ShouldBeNull();
    }

    [Fact]
    public void AbortIfPending_ShouldNotThrow_WhenAlreadyAborted()
    {
        MessageStreamProvider<IMessage> provider = new();
        provider.Abort();

        Exception? exception = Record.Exception(provider.AbortIfPending);

        exception.ShouldBeNull();
        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteAsync_ShouldNotThrow_WhenAlreadyCompleted()
    {
        MessageStreamProvider<IMessage> provider = new();
        await provider.CompleteAsync().AsTask().WaitAsync(Timeout);

        Exception? exception = await Record.ExceptionAsync(() => provider.CompleteAsync().AsTask().WaitAsync(Timeout));

        exception.ShouldBeNull();
        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteAsync_ShouldReturnImmediately_WhenAlreadyCompleting()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task<int> pendingPushTask = provider.PushAsync(new TestEventOne());
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream.ShouldNotBeNull().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        // The completion waits for the subscriber to pull the next message
        Task completeTask = provider.CompleteAsync().AsTask();
        Task reentrantCompleteTask = provider.CompleteAsync().AsTask();

        reentrantCompleteTask.IsCompletedSuccessfully.ShouldBeTrue();
        completeTask.IsCompleted.ShouldBeFalse();
        provider.IsCompletedOrAborted.ShouldBeFalse();

        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
        (await pendingPushTask.WaitAsync(Timeout)).ShouldBe(1);
        await completeTask.WaitAsync(Timeout);
        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task Abort_ShouldReturnImmediately_WhenCompleting()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        Task<int> pendingPushTask = provider.PushAsync(new TestEventOne());
        await using IAsyncEnumerator<TestEventOne> enumerator = lazyStream.Stream.ShouldNotBeNull().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeTrue();

        // The completion waits for the subscriber to pull the next message
        Task completeTask = provider.CompleteAsync().AsTask();
        await Task.Run(provider.Abort).WaitAsync(Timeout);

        pendingPushTask.IsCompleted.ShouldBeFalse();
        provider.IsCompletedOrAborted.ShouldBeFalse();

        (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout)).ShouldBeFalse();
        (await pendingPushTask.WaitAsync(Timeout)).ShouldBe(1);
        await completeTask.WaitAsync(Timeout);
        provider.IsCompletedOrAborted.ShouldBeTrue();
    }

    [Fact]
    public async Task PushAsync_ShouldNotPushMessage_WhenCancellationIsRequested()
    {
        MessageStreamProvider<IMessage> provider = new();
        ILazyMessageStreamEnumerable<TestEventOne> lazyStream = provider.CreateLazyStream<TestEventOne>();
        using CancellationTokenSource cancellationTokenSource = new();
        await cancellationTokenSource.CancelAsync();

        int pushedCount = await provider
            .PushAsync(new TestEventOne(), false, cancellationToken: cancellationTokenSource.Token)
            .WaitAsync(Timeout);

        pushedCount.ShouldBe(0);
        lazyStream.Stream.ShouldBeNull();
    }

    [Fact]
    public void Dispose_ShouldNotThrow_WhenCalledTwice()
    {
        MessageStreamProvider<IMessage> provider = new();
        provider.Dispose();

        Exception? exception = Record.Exception(provider.Dispose);

        exception.ShouldBeNull();
    }

    private static async Task AbortAndWaitForPendingPushAsync(MessageStreamProvider provider, Task pendingPushTask)
    {
        provider.Abort();

        Func<Task> act = () => pendingPushTask.WaitAsync(Timeout);
        await act.ShouldThrowAsync<OperationCanceledException>();
    }

    private static async Task ShouldBeCanceledAsync(Task task)
    {
        Exception? exception = await Record.ExceptionAsync(() => task.WaitAsync(Timeout));
        exception.ShouldBeAssignableTo<OperationCanceledException>();
    }

    // Enumerates the stream, once created, until it's completed or aborted, optionally collecting the received messages
    private static Task EnumerateAsync<TMessage>(ILazyMessageStreamEnumerable<TMessage> lazyStream, List<TMessage>? messages = null) =>
        Task.Run(async () =>
        {
            await lazyStream.WaitUntilCreatedAsync();

            await foreach (TMessage message in lazyStream.Stream!)
            {
                messages?.Add(message);
            }
        });

    private class TestEvent : IEvent;

    private class TestEventOne : TestEvent;

    private class TestEventTwo : TestEvent;

    private class TestCommandOne : IMessage;

    private sealed class BlockingMessageFilter : IMessageFilter
    {
        private readonly ManualResetEventSlim _entered;

        private readonly ManualResetEventSlim _continueProcessing;

        public BlockingMessageFilter(ManualResetEventSlim entered, ManualResetEventSlim continueProcessing)
        {
            _entered = entered;
            _continueProcessing = continueProcessing;
        }

        public bool MustProcess(object message)
        {
            _entered.Set();
            _continueProcessing.Wait();
            return true;
        }
    }

    private class TestEnvelope : IEnvelope
    {
        public TestEnvelope(object? message)
        {
            Message = message;
        }

        public object? Message { get; }

        public Type MessageType => Message?.GetType() ?? typeof(object);
    }
}
