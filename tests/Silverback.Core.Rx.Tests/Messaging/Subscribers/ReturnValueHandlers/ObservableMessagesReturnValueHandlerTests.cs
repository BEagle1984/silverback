// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Reactive.Linq;
using Shouldly;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Subscribers.ReturnValueHandlers;
using Silverback.Tests.Core.Rx.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Core.Rx.Messaging.Subscribers.ReturnValueHandlers;

public class ObservableMessagesReturnValueHandlerTests
{
    [Fact]
    public void CanHandle_ShouldReturnTrue_WhenObservableOfMessages()
    {
        ObservableMessagesReturnValueHandler handler = new(new BusOptions());

        bool result = handler.CanHandle(Observable.Return(new TestEventOne()));

        result.ShouldBeTrue();
    }

    [Fact]
    public void CanHandle_ShouldReturnFalse_WhenReturnValueIsNull()
    {
        ObservableMessagesReturnValueHandler handler = new(new BusOptions());

        bool result = handler.CanHandle(null!);

        result.ShouldBeFalse();
    }
}
