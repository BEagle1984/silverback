// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Tests.Core.Rx.TestTypes.Messages;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Core.Rx.Util;

public class ObservableTypeParameterExtensionsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task OfType_ShouldReturnObjectsOfMatchingType_WhenTypeSpecifiedViaParameter()
    {
        TestEventOne eventOne = new();
        TestEventOne otherEventOne = new();
        IObservable<object> source = new object[] { eventOne, new TestEventTwo(), otherEventOne }.ToObservable();

        IObservable<object> observable = source.OfType(typeof(TestEventOne));

        (observable is IObservable<TestEventOne>).ShouldBeTrue();
        IList<object> results = await observable.ToList().ToTask().WaitAsync(Timeout);
        results.ShouldBe([eventOne, otherEventOne]);
    }

    // An IObservable<int> isn't an IObservable<object>, because the variance doesn't apply to the value types
    [Fact]
    public async Task OfType_ShouldReturnEmptyObservable_WhenValueTypeSpecifiedViaParameter()
    {
        IObservable<object> source = new object[] { 1, new TestEventOne(), 2 }.ToObservable();

        IObservable<object> observable = source.OfType(typeof(int));

        IList<object> results = await observable.ToList().ToTask().WaitAsync(Timeout);
        results.ShouldBeEmpty();
    }
}
