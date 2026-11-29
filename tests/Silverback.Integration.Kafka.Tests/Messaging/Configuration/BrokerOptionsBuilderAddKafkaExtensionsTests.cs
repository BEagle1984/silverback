// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Diagnostics;
using Silverback.Messaging.Sequences.Chunking;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Configuration;

public class BrokerOptionsBuilderAddKafkaExtensionsTests
{
    [Fact]
    public void AddKafka_ShouldThrow_WhenIdentifiersTrackerFactoryNotRegistered()
    {
        ServiceCollection services = [];
        services.AddSingleton(new ChunkEnricherFactory());
        services.AddSingleton(new ActivityEnricherFactory());
        BrokerOptionsBuilder builder = new(new SilverbackBuilder(services));

        Action act = () => builder.AddKafka();

        act.ShouldThrow<InvalidOperationException>().Message.ShouldBe(
            "BrokerMessageIdentifiersTrackerFactory not found, WithConnectionToMessageBroker has not been called.");
    }
}
