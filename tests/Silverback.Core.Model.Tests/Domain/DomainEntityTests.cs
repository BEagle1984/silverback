// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Linq;
using Shouldly;
using Silverback.Tests.Core.Model.TestTypes.Domain;
using Xunit;

namespace Silverback.Tests.Core.Model.Domain;

public class DomainEntityTests
{
    [Fact]
    public void AddEvent_ShouldAddEventInstance()
    {
        TestAggregateRoot entity = new();

        entity.AddEvent(new TestDomainEventOne());
        entity.AddEvent(new TestDomainEventTwo());
        entity.AddEvent(new TestDomainEventOne());

        entity.DomainEvents.ShouldNotBeNull();
        entity.DomainEvents.Count().ShouldBe(3);
        entity.DomainEvents.ShouldAllBe(domainEvent => domainEvent.Source == entity);
    }

    [Fact]
    public void AddEvent_ShouldAddEventType()
    {
        TestAggregateRoot entity = new();

        entity.AddEvent<TestDomainEventOne>();
        entity.AddEvent<TestDomainEventTwo>();
        entity.AddEvent<TestDomainEventOne>();

        entity.DomainEvents.ShouldNotBeNull();
        entity.DomainEvents.Count().ShouldBe(3);
        entity.DomainEvents.ShouldAllBe(domainEvent => domainEvent.Source == entity);
    }

    [Fact]
    public void AddEvent_ShouldDiscardDuplicatedEvents_WhenNotAllowMultiple()
    {
        TestAggregateRoot entity = new();

        entity.AddEvent<TestDomainEventOne>(false);
        entity.AddEvent<TestDomainEventTwo>(false);
        entity.AddEvent<TestDomainEventOne>(false);

        entity.DomainEvents.Count().ShouldBe(2);
    }

    [Fact]
    public void DomainEvents_ShouldReturnEmptyCollection_WhenNoEventWasAdded()
    {
        TestAggregateRoot entity = new();

        entity.DomainEvents.ShouldNotBeNull();
        entity.DomainEvents.ShouldBeEmpty();
    }

    [Fact]
    public void ClearMessages_ShouldClearEvents()
    {
        TestAggregateRoot entity = new();

        entity.AddEvent<TestDomainEventOne>();
        entity.AddEvent<TestDomainEventTwo>();
        entity.AddEvent<TestDomainEventOne>();
        entity.ClearMessages();

        entity.DomainEvents.ShouldNotBeNull();
        entity.DomainEvents.ShouldBeEmpty();
    }
}
