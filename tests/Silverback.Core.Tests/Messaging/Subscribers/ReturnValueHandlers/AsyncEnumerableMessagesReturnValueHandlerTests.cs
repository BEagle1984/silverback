// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Subscribers.ReturnValueHandlers;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Subscribers.ReturnValueHandlers;

public class AsyncEnumerableMessagesReturnValueHandlerTests
{
    [Fact]
    public void CanHandle_ShouldReturnTrue_WhenAsyncEnumerableOfMessages()
    {
        AsyncEnumerableMessagesReturnValueHandler handler = new(new BusOptions());
        IAsyncEnumerable<TestMessage> messages = new[] { new TestMessage() }.ToAsyncEnumerable();

        bool result = handler.CanHandle(messages);

        result.ShouldBeTrue();
    }

    [Fact]
    public void CanHandle_ShouldReturnFalse_WhenReturnValueIsNull()
    {
        AsyncEnumerableMessagesReturnValueHandler handler = new(new BusOptions());

        bool result = handler.CanHandle(null!);

        result.ShouldBeFalse();
    }

    private sealed class TestMessage : IMessage;
}
