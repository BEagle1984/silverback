// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Messages;
using Xunit;

namespace Silverback.Tests.Core.Messaging.Messages;

public class MessagesSourceTests
{
    [Fact]
    public void GetMessages_ShouldReturnNull_WhenNoEventWasAdded()
    {
        TestMessagesSource source = new();

        source.GetMessages().ShouldBeNull();
    }

    [Fact]
    public void ClearMessages_ShouldDoNothing_WhenNoEventWasAdded()
    {
        TestMessagesSource source = new();

        source.ClearMessages();

        source.GetMessages().ShouldBeNull();
    }

    [Fact]
    public void AddEvent_ShouldSetSource_WhenEventIsMessageWithSource()
    {
        TestMessagesSource source = new();
        TestEventWithSource eventWithSource = new();

        source.AddEvent(eventWithSource);

        source.GetMessages().ShouldBe([eventWithSource]);
        eventWithSource.Source.ShouldBeSameAs(source);
    }

    [Fact]
    public void AddEvent_ShouldAddEvent_WhenEventIsNotMessageWithSource()
    {
        TestMessagesSource source = new();
        TestEvent testEvent = new();

        source.AddEvent(testEvent);

        source.GetMessages().ShouldBe([testEvent]);
    }

    [Fact]
    public void RemoveEvent_ShouldRemoveEvent()
    {
        TestMessagesSource source = new();
        TestEvent testEvent1 = new();
        TestEvent testEvent2 = new();
        source.AddEvent(testEvent1);
        source.AddEvent(testEvent2);

        source.RemoveEvent(testEvent1);

        source.GetMessages().ShouldBe([testEvent2]);
    }

    [Fact]
    public void RemoveEvent_ShouldDoNothing_WhenNoEventWasAdded()
    {
        TestMessagesSource source = new();

        source.RemoveEvent(new TestEvent());

        source.GetMessages().ShouldBeNull();
    }

    private sealed class TestMessagesSource : MessagesSource<object>
    {
        public new void AddEvent(object @event) => base.AddEvent(@event);

        public new void RemoveEvent(object @event) => base.RemoveEvent(@event);
    }

    private sealed class TestEvent;

    private sealed class TestEventWithSource : IMessageWithSource
    {
        public object? Source { get; set; }
    }
}
