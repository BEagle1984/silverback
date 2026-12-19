// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Xunit;

namespace Silverback.Tests.Storage.Memory.Messaging.Producing.TransactionalOutbox;

public class InMemoryOutboxTests
{
    [Fact]
    public void Add_ShouldAddItemToOutbox()
    {
        OutboxMessage outboxMessage1 = new(null, null, "1");
        OutboxMessage outboxMessage2 = new(null, null, "2");
        OutboxMessage outboxMessage3 = new(null, null, "3");
        InMemoryOutbox outbox = new(TimeProvider.System);
        outbox.Add(outboxMessage1);
        outbox.Add(outboxMessage2);
        outbox.Add(outboxMessage3);

        outbox.Get(3).ShouldBe([outboxMessage1, outboxMessage2, outboxMessage3]);
    }

    [Fact]
    public void Remove_ShouldRemoveItemsFromOutbox()
    {
        OutboxMessage outboxMessage1 = new(null, null, "1");
        OutboxMessage outboxMessage2 = new(null, null, "2");
        OutboxMessage outboxMessage3 = new(null, null, "3");
        InMemoryOutbox outbox = new(TimeProvider.System);
        outbox.Add(outboxMessage1);
        outbox.Add(outboxMessage2);
        outbox.Add(outboxMessage3);

        outbox.Remove([outboxMessage1, outboxMessage2]);

        outbox.Get(10).ShouldBe([outboxMessage3]);
    }

    [Fact]
    public void Get_ShouldReturnMessagesBatchInChronologicalOrder()
    {
        OutboxMessage outboxMessage1 = new(null, null, "1");
        OutboxMessage outboxMessage2 = new(null, null, "2");
        OutboxMessage outboxMessage3 = new(null, null, "3");
        InMemoryOutbox outbox = new(TimeProvider.System);
        outbox.Add(outboxMessage1);
        outbox.Add(outboxMessage2);
        outbox.Add(outboxMessage3);

        outbox.Get(2).ShouldBe([outboxMessage1, outboxMessage2]);
    }

    [Fact]
    public void Get_ShouldReturnEmptyCollectionIfOutboxIsEmpty()
    {
        InMemoryOutbox outbox = new(TimeProvider.System);

        outbox.Get(3).ShouldBeEmpty();
    }

    [Fact]
    public void Get_ShouldReturnTheSameItemsIfNotRemoved()
    {
        OutboxMessage outboxMessage1 = new(null, null, "1");
        OutboxMessage outboxMessage2 = new(null, null, "2");
        OutboxMessage outboxMessage3 = new(null, null, "3");
        InMemoryOutbox outbox = new(TimeProvider.System);
        outbox.Add(outboxMessage1);
        outbox.Add(outboxMessage2);
        outbox.Add(outboxMessage3);

        IReadOnlyCollection<OutboxMessage> batch1 = outbox.Get(3);
        IReadOnlyCollection<OutboxMessage> batch2 = outbox.Get(3);

        batch2.ShouldBe(batch1);
    }

    [Fact]
    public void ItemsCount_ShouldReturnItemsCount()
    {
        OutboxMessage outboxMessage1 = new(null, null, "1");
        OutboxMessage outboxMessage2 = new(null, null, "2");
        OutboxMessage outboxMessage3 = new(null, null, "3");
        InMemoryOutbox outbox = new(TimeProvider.System);
        outbox.Add(outboxMessage1);
        outbox.Add(outboxMessage2);
        outbox.Add(outboxMessage3);

        int count = outbox.ItemsCount;

        count.ShouldBe(3);
    }

    [Fact]
    public void ItemsCount_ShouldReturnZero_WhenTheOutboxIsEmpty()
    {
        InMemoryOutbox outbox = new(TimeProvider.System);

        int count = outbox.ItemsCount;

        count.ShouldBe(0);
    }

    [Fact]
    public void GetMaxAge_ShouldReturnOldestItemAge()
    {
        FakeTimeProvider timeProvider = new();
        InMemoryOutbox outbox = new(timeProvider);
        outbox.Add(new OutboxMessage(null, null, "1"));
        timeProvider.Advance(TimeSpan.FromMinutes(2));
        outbox.Add(new OutboxMessage(null, null, "2"));
        timeProvider.Advance(TimeSpan.FromMinutes(1));

        outbox.GetMaxAge().ShouldBe(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public void GetMaxAge_ShouldReturnZero_WhenTheOutboxIsEmpty()
    {
        InMemoryOutbox outbox = new(TimeProvider.System);

        outbox.GetMaxAge().ShouldBe(TimeSpan.Zero);
    }
}
