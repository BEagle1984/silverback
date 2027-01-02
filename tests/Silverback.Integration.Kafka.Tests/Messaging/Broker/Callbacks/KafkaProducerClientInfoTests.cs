// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Shouldly;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Configuration.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Callbacks;

public class KafkaProducerClientInfoTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("transactional1|suffix")]
    public void TransactionalId_ShouldReturnConfiguredOne(string? transactionalId)
    {
        KafkaProducerClientInfo client = new("client1", new KafkaProducerConfiguration { TransactionalId = transactionalId });

        client.TransactionalId.ShouldBe(transactionalId);
    }
}
