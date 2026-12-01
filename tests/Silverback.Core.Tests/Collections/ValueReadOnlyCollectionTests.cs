// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Silverback.Collections;
using Xunit;

namespace Silverback.Tests.Core.Collections;

public class ValueReadOnlyCollectionTests
{
    [SuppressMessage("ReSharper", "InconsistentNaming", Justification = "TestData")]
    public static TheoryData<string[], string[], bool> Equals_ShouldCompareStringsCollection_TestData =>
        new()
        {
            {
                ["a", "b", "c"],
                ["a", "b", "c"],
                true
            },
            {
                ["a", "b", "c"],
                ["a", "b"],
                false
            },
            {
                ["a", "c"],
                ["a", "b", "c"],
                false
            },
            {
                ["a", "b", "c"],
                ["d", "e", "f"],
                false
            }
        };

    [Theory]
    [MemberData(nameof(Equals_ShouldCompareStringsCollection_TestData))]
    public void Equals_ShouldCompareStringsCollection(string[] values1, string[] values2, bool expected)
    {
        ValueReadOnlyCollection<string> collection1 = new(values1);
        ValueReadOnlyCollection<string> collection2 = new(values2);

        collection1.Equals(collection2).ShouldBe(expected);
        collection1.GetHashCode().Equals(collection2.GetHashCode()).ShouldBe(expected);
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldReturnFalse_WhenOtherIsNull()
    {
        ValueReadOnlyCollection<string> collection = new(["a", "b"]);

        collection.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Equals_ShouldReturnTrue_WhenOtherIsSameInstance()
    {
        ValueReadOnlyCollection<string> collection = new(["a", "b"]);

        collection.Equals(collection).ShouldBeTrue();
    }

    [Fact]
    [SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code", Justification = "Test code")]
    public void Equals_ShouldCompareCollection_WhenOtherIsObject()
    {
        ValueReadOnlyCollection<string> collection = new(["a", "b"]);

        collection.Equals((object?)null).ShouldBeFalse();
        collection.Equals((object)collection).ShouldBeTrue();
        collection.Equals((object)new ValueReadOnlyCollection<string>(["a", "b"])).ShouldBeTrue();
        collection.Equals((object)new ValueReadOnlyCollection<string>(["a", "c"])).ShouldBeFalse();
        collection.Equals(new[] { "a", "b" }).ShouldBeFalse();
    }

    [Fact]
    public void GetEnumerator_ShouldEnumerateItems_WhenUsingNonGenericEnumerator()
    {
        ValueReadOnlyCollection<int> collection = new([1, 2, 3]);
        List<object?> items = [];

        foreach (object? item in (IEnumerable)collection)
        {
            items.Add(item);
        }

        items.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void Count_ShouldReturnCount()
    {
        ValueReadOnlyCollection<int> collection = new([1, 2, 3]);
        collection.Count.ShouldBe(3);
    }

    [Fact]
    public void Empty_ShouldReturnStaticEmptyCollection()
    {
        ValueReadOnlyCollection<string> empty1 = ValueReadOnlyCollection.Empty<string>();
        ValueReadOnlyCollection<string> empty2 = ValueReadOnlyCollection.Empty<string>();

        empty1.ShouldBeEmpty();
        empty1.ShouldBeSameAs(empty2);
    }
}
