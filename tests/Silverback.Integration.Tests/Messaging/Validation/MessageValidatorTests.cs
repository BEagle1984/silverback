// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Silverback.Messaging.Validation;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Validation;

public class MessageValidatorTests
{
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

    private sealed class MessageWithObjectPayload
    {
        public object? Payload { get; init; }
    }
}
