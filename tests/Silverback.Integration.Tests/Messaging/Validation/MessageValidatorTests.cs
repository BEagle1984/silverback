// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Silverback.Messaging.Validation;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Validation;

public class MessageValidatorTests
{
    [Fact]
    public void IsValid_ShouldReturnTrue_WhenNestedCollectionItemsAreValid()
    {
        MessageWithNestedCollection message = new()
        {
            Items = [new NestedModel { Value = "one" }, new NestedModel { Value = "two" }]
        };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    public void IsValid_ShouldReturnFalseAndReportEachInvalidItem_WhenNestedCollectionItemsAreInvalid()
    {
        MessageWithNestedCollection message = new()
        {
            Items =
            [
                new NestedModel { Value = "123456" },
                new NestedModel { Value = "valid" },
                new NestedModel { Value = "abcdefg" }
            ]
        };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();
        validationErrors.ShouldBe(
            $"{Environment.NewLine}- The field Value must be a string with a maximum length of 5." +
            $"{Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldReturnFalse_WhenOnlyLastNestedCollectionItemIsInvalid()
    {
        MessageWithNestedCollection message = new()
        {
            Items = [new NestedModel { Value = "valid" }, new NestedModel { Value = "123456" }]
        };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();
        validationErrors.ShouldBe($"{Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldThrow_WhenNestedCollectionItemIsInvalidAndModeIsThrowException()
    {
        MessageWithNestedCollection message = new()
        {
            Items = [new NestedModel { Value = "123456" }]
        };

        Action act = () => MessageValidator.IsValid(message, MessageValidationMode.ThrowException, out _);

        act.ShouldThrow<MessageValidationException>().Message.ShouldBe(
            $"The message is not valid: {Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldReturnTrue_WhenPayloadIsPrimitiveArray()
    {
        MessageWithObjectPayload message = new() { Payload = new[] { 1, 2, 3 } };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    public void IsValid_ShouldReturnTrue_WhenPayloadIsCollectionOfPrimitives()
    {
        MessageWithObjectPayload message = new() { Payload = new List<object> { 1, 2, 3 } };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    public void IsValid_ShouldReturnTrue_WhenPayloadIsArrayOfNonPrimitiveValueTypes()
    {
        MessageWithObjectPayload message = new() { Payload = new[] { Guid.NewGuid(), Guid.NewGuid() } };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    [SuppressMessage("Performance", "CA1814:Prefer jagged arrays over multidimensional", Justification = "Test multidimensional arrays")]
    public void IsValid_ShouldReturnTrue_WhenPayloadIsMultidimensionalArrayOfReferenceTypes()
    {
        MessageWithObjectPayload message = new() { Payload = new[,] { { "one", "two" }, { "three", "four" } } };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    public void IsValid_ShouldReturnFalseAndReportInvalidItem_WhenMessageIsArrayOfReferenceTypes()
    {
        NestedModel[] message = [new() { Value = "valid" }, new() { Value = "123456" }];

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();
        validationErrors.ShouldBe($"{Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldSkipNullItems_WhenNestedCollectionContainsNull()
    {
        MessageWithNestedCollection message = new()
        {
            Items = [null!, new NestedModel { Value = "123456" }]
        };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();
        validationErrors.ShouldBe($"{Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldReturnTrue_WhenObjectGraphContainsCycles()
    {
        TreeNode root = new() { Name = "root" };
        TreeNode child = new() { Name = "child", Parent = root };
        root.Children.Add(child);
        root.Parent = root;

        bool result = MessageValidator.IsValid(root, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeTrue();
        validationErrors.ShouldBeNull();
    }

    [Fact]
    public void IsValid_ShouldReturnFalseAndReportEachInvalidObjectOnce_WhenObjectGraphContainsCycles()
    {
        TreeNode first = new() { Name = "first" };
        TreeNode second = new() { Name = "second", IsInvalid = true, Parent = first };
        TreeNode third = new() { Name = "third", IsInvalid = true, Parent = second };
        first.Parent = third;
        first.Children.Add(second);
        second.Children.Add(third);
        third.Children.Add(first);

        bool result = MessageValidator.IsValid(first, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();

        // The parent of the first node is validated before its children
        validationErrors.ShouldBe($"{Environment.NewLine}- third is invalid{Environment.NewLine}- second is invalid");
    }

    [Fact]
    public void IsValid_ShouldReportInvalidObjectOnce_WhenObjectIsReferencedMultipleTimes()
    {
        NestedModel invalidItem = new() { Value = "123456" };
        MessageWithNestedCollection message = new() { Items = [invalidItem, invalidItem] };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out string? validationErrors);

        result.ShouldBeFalse();
        validationErrors.ShouldBe($"{Environment.NewLine}- The field Value must be a string with a maximum length of 5.");
    }

    [Fact]
    public void IsValid_ShouldEnumerateCollectionOnce_WhenCollectionIsReferencedMultipleTimes()
    {
        CountingCollection collection = new([new NestedModel { Value = "valid" }]);
        MessageWithTwoCollections message = new() { First = collection, Second = collection };

        bool result = MessageValidator.IsValid(message, MessageValidationMode.LogWarning, out _);

        result.ShouldBeTrue();
        collection.EnumerationCount.ShouldBe(1);
    }

    private sealed class MessageWithNestedCollection
    {
        public List<NestedModel>? Items { get; init; }
    }

    private sealed class NestedModel
    {
        [StringLength(5)]
        public string? Value { get; init; }
    }

    private sealed class TreeNode : IValidatableObject
    {
        public string? Name { get; init; }

        public bool IsInvalid { get; init; }

        public TreeNode? Parent { get; set; }

        [SuppressMessage("ReSharper", "CollectionNeverQueried.Local", Justification = "Read by the validator through reflection")]
        public List<TreeNode> Children { get; } = [];

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (IsInvalid)
                yield return new ValidationResult($"{Name} is invalid");
        }
    }

    private sealed class MessageWithTwoCollections
    {
        public CountingCollection? First { get; init; }

        public CountingCollection? Second { get; init; }
    }

    private sealed class CountingCollection : IEnumerable<NestedModel>
    {
        private readonly List<NestedModel> _items;

        public CountingCollection(List<NestedModel> items)
        {
            _items = items;
        }

        public int EnumerationCount { get; private set; }

        public IEnumerator<NestedModel> GetEnumerator()
        {
            EnumerationCount++;
            return _items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class MessageWithObjectPayload
    {
        public object? Payload { get; init; }
    }
}
