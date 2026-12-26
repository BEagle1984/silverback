// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class SubscribersCancellationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task GetChannelTokenSource_ShouldReturnSameSourceUntilCanceled()
    {
        SubscribersCancellation cancellation = new();
        CancellationTokenSource tokenSource1 = cancellation.GetChannelTokenSource("1");
        CancellationTokenSource tokenSource2 = cancellation.GetChannelTokenSource("2");

        tokenSource2.ShouldNotBeSameAs(tokenSource1);
        cancellation.GetChannelTokenSource("1").ShouldBeSameAs(tokenSource1);

        await tokenSource1.CancelAsync().WaitAsync(Timeout);
        CancellationTokenSource nextTokenSource1 = cancellation.GetChannelTokenSource("1");

        nextTokenSource1.ShouldNotBeSameAs(tokenSource1);
        nextTokenSource1.IsCancellationRequested.ShouldBeFalse();
        cancellation.GetChannelTokenSource("1").ShouldBeSameAs(nextTokenSource1);
        cancellation.GetChannelTokenSource("2").ShouldBeSameAs(tokenSource2);
        tokenSource2.IsCancellationRequested.ShouldBeFalse();
        cancellation.ConsumerToken.IsCancellationRequested.ShouldBeFalse();

        // The canceled one is released: only the consumer's token and the one of each channel are left
        cancellation.CancelAll().Count.ShouldBe(3);
    }

    [Fact]
    public async Task CancelAll_ShouldCancelEveryToken()
    {
        SubscribersCancellation cancellation = new();
        CancellationTokenSource tokenSource1 = cancellation.GetChannelTokenSource("1");
        CancellationTokenSource tokenSource2 = cancellation.GetChannelTokenSource("2");

        await Task.WhenAll(cancellation.CancelAll()).WaitAsync(Timeout);

        tokenSource1.IsCancellationRequested.ShouldBeTrue();
        tokenSource2.IsCancellationRequested.ShouldBeTrue();
        cancellation.ConsumerToken.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task CancelAll_ShouldCancelEveryTokenBeforeAnyCallbackCompletes()
    {
        SubscribersCancellation cancellation = new();
        CancellationTokenSource tokenSource1 = cancellation.GetChannelTokenSource("1");
        CancellationTokenSource tokenSource2 = cancellation.GetChannelTokenSource("2");

        // Each callback waits for the cancellation of the other token
        await using CancellationTokenRegistration registration1 =
            tokenSource1.Token.Register(() => tokenSource2.Token.WaitHandle.WaitOne(Timeout).ShouldBeTrue());
        await using CancellationTokenRegistration registration2 =
            tokenSource2.Token.Register(() => tokenSource1.Token.WaitHandle.WaitOne(Timeout).ShouldBeTrue());

        await Task.WhenAll(cancellation.CancelAll()).WaitAsync(Timeout);
    }

    [Fact]
    public async Task CancelAll_ShouldReturnFailureOfEveryToken()
    {
        SubscribersCancellation cancellation = new();
        CancellationTokenSource tokenSource1 = cancellation.GetChannelTokenSource("1");
        CancellationTokenSource tokenSource2 = cancellation.GetChannelTokenSource("2");
        await using CancellationTokenRegistration registration1 =
            tokenSource1.Token.Register(() => throw new InvalidOperationException("test 1"));
        await using CancellationTokenRegistration registration2 =
            tokenSource2.Token.Register(() => throw new InvalidOperationException("test 2"));

        IReadOnlyCollection<Task> callbacks = cancellation.CancelAll();

        await Should.ThrowAsync<AggregateException>(Task.WhenAll(callbacks).WaitAsync(Timeout));
        callbacks.Where(task => task.IsFaulted)
            .Select(task => task.Exception!.Flatten().InnerException!.Message)
            .ShouldBe(["test 1", "test 2"], ignoreOrder: true);
    }
}
