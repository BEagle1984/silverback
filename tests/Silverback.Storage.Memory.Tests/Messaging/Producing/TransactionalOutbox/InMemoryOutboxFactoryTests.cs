// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Shouldly;
using Silverback.Lock;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Xunit;

namespace Silverback.Tests.Storage.Memory.Messaging.Producing.TransactionalOutbox;

public class InMemoryOutboxFactoryTests
{
    [Fact]
    public void GetOutbox_ShouldReturnInMemoryOutboxAccordingToSettings()
    {
        InMemoryOutboxFactory factory = new();

        InMemoryOutbox outboxA1 = factory.GetOutbox(new InMemoryOutboxSettings("A"), TimeProvider.System);
        InMemoryOutbox outboxB1 = factory.GetOutbox(new InMemoryOutboxSettings("B"), TimeProvider.System);
        InMemoryOutbox outboxA2 = factory.GetOutbox(new InMemoryOutboxSettings("A"), TimeProvider.System);
        InMemoryOutbox outboxB2 = factory.GetOutbox(new InMemoryOutboxSettings("B"), TimeProvider.System);
        InMemoryOutbox outboxC = factory.GetOutbox(new MyOutboxSettings(), TimeProvider.System);

        outboxA1.ShouldBeSameAs(outboxA2);
        outboxB1.ShouldBeSameAs(outboxB2);
        outboxA1.ShouldNotBeSameAs(outboxB1);
        outboxA2.ShouldNotBeSameAs(outboxB2);
        outboxC.ShouldNotBeSameAs(outboxA1);
        outboxC.ShouldNotBeSameAs(outboxB1);
    }

    private record MyOutboxSettings : OutboxSettings
    {
        public override DistributedLockSettings? GetCompatibleLockSettings() => null;
    }
}
