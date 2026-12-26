// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Subscribers;
using Silverback.Tests.Logging;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Publishing;

public class SubscriberResultsCollectorTests
{
    private readonly LoggerSubstitute<Publisher> _logger = new(LogLevel.Trace);

    private readonly SubscriberResultsCollector _collector;

    public SubscriberResultsCollectorTests()
    {
        _collector = new SubscriberResultsCollector(new SilverbackLogger<Publisher>(new MappedLevelsLogger<Publisher>([], _logger)));
    }

    [Fact]
    public void Collect_ShouldReturnEmptyCollection_WhenNothingIsReturned()
    {
        SubscriberInvocationResults exclusiveResults = new(MethodInvocationResult.Invoked, null);
        SubscriberInvocationResults nonExclusiveResults = new(null, [MethodInvocationResult.NotInvoked, MethodInvocationResult.Invoked]);

        _collector.Collect(default, default, typeof(string)).ShouldBeEmpty();
        _collector.Collect(exclusiveResults, nonExclusiveResults, typeof(string)).ShouldBeEmpty();
    }

    [Fact]
    public void Collect_ShouldReturnDirectAndForwardedResults_ExclusiveSubscribersFirst()
    {
        SubscriberInvocationResults exclusiveResults = new(MethodInvocationResult.WithReturnValue("one"), null);
        SubscriberInvocationResults nonExclusiveResults = new(
            null,
            [
                MethodInvocationResult.WithForwardedResults(["two", null]),
                MethodInvocationResult.Invoked,
                MethodInvocationResult.WithReturnValue("three")
            ]);

        IReadOnlyCollection<object?> results = _collector.Collect(exclusiveResults, nonExclusiveResults, typeof(string));

        results.ShouldBe(["one", "two", null, "three"]);
    }

    [Theory]
    [InlineData(typeof(string), typeof(string))]
    [InlineData(typeof(object), typeof(string))]
    [InlineData(typeof(string), typeof(object))]
    [InlineData(typeof(string), typeof(IEnumerable<char>))]
    [InlineData(typeof(IEnumerable<char>), typeof(string))]
    [InlineData(typeof(IComparable), typeof(int?))]
    [InlineData(typeof(int?), typeof(IComparable))]
    [InlineData(typeof(Uri), typeof(IComparable))] // A type derived from Uri may implement it
    [InlineData(typeof(IComparable), typeof(Uri))]
    [InlineData(typeof(IComparable), typeof(IDisposable))]
    [InlineData(typeof(string[]), typeof(IEnumerable<string>))]
    public void Collect_ShouldReturnNullResult_WhenDeclaredTypeIsCompatible(Type declaredType, Type expectedType)
    {
        SubscriberInvocationResults results = new(MethodInvocationResult.WithNullReturnValue(declaredType), null);

        _collector.Collect(default, results, expectedType).ShouldBe([null]);
        _logger.DidNotReceive(LogLevel.Debug, null, eventId: 11);
    }

    [Theory]
    [InlineData(typeof(int?), typeof(string))]
    [InlineData(typeof(string), typeof(int?))]
    [InlineData(typeof(int?), typeof(long?))]
    [InlineData(typeof(string), typeof(Uri))]
    [InlineData(typeof(string), typeof(IDisposable))]
    [InlineData(typeof(IDisposable), typeof(string))]
    [InlineData(typeof(object[]), typeof(string))]
    [InlineData(typeof(object[]), typeof(IEnumerable<string>))]
    [InlineData(typeof(IEnumerable<string>), typeof(object[]))]
    [InlineData(typeof(IComparable[]), typeof(Uri[]))]
    [InlineData(typeof(Func<IComparable>), typeof(Func<IConvertible>))]
    [InlineData(typeof(int[]), typeof(IEnumerable<string>))]
    [InlineData(typeof(Func<int>), typeof(Func<long>))]
    public void Collect_ShouldDiscardNullResult_WhenDeclaredTypeIsNotCompatible(Type declaredType, Type expectedType)
    {
        SubscriberInvocationResults results = new(MethodInvocationResult.WithNullReturnValue(declaredType), null);

        _collector.Collect(default, results, expectedType).ShouldBeEmpty();
        _logger.Received(
            LogLevel.Debug,
            null,
            $"Discarding result of type {declaredType.FullName} because doesn't match expected return type {expectedType.FullName}",
            11);
    }

    [Fact]
    public void Collect_ShouldNotDiscardNullResult_WhenNoResultIsExpected()
    {
        SubscriberInvocationResults results = new(MethodInvocationResult.WithNullReturnValue(typeof(string)), null);

        _collector.Collect(results, default, null).ShouldBe([null]);
    }

    [Fact]
    public void Cast_ShouldDiscardResultsOfOtherTypes()
    {
        IReadOnlyCollection<string> results = _collector.Cast<string>(["one", 2, "three"]);

        results.ShouldBe(["one", "three"]);
        _logger.Received(
            LogLevel.Debug,
            null,
            "Discarding result of type System.Int32 because doesn't match expected return type System.String",
            11);
    }

    [Fact]
    public void Cast_ShouldReturnNullResults_WhenExpectedTypeIsNullable()
    {
        _collector.Cast<string?>([null]).ShouldBe([null]);
        _collector.Cast<int?>([1, null]).ShouldBe([1, null]);
    }

    [Fact]
    public void Cast_ShouldDiscardNullResults_WhenExpectedTypeIsNonNullableValueType()
    {
        IReadOnlyCollection<int> results = _collector.Cast<int>([1, null]);

        results.ShouldBe([1]);
    }

    [Fact]
    public void Cast_ShouldReturnEmptyCollection_WhenThereAreNoResults() => _collector.Cast<string>([]).ShouldBeEmpty();
}
