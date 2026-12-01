// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers.ReturnValueHandlers;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers.ReturnValueHandlers;

public class SingleMessageReturnValueHandlerTests
{
    [Fact]
    public void CanHandle_ShouldReturnTrue_WhenMessage()
    {
        SingleMessageReturnValueHandler handler = new(new BusOptions());

        bool result = handler.CanHandle(new TestMessage());

        result.ShouldBeTrue();
    }

    [Fact]
    public void CanHandle_ShouldReturnFalse_WhenReturnValueIsNull()
    {
        SingleMessageReturnValueHandler handler = new(new BusOptions());

        bool result = handler.CanHandle(null!);

        result.ShouldBeFalse();
    }

    private sealed class TestMessage : IMessage;
}
