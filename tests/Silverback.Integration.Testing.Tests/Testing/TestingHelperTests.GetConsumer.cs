// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Testing.Testing;

public partial class TestingHelperTests
{
    [Fact]
    public void GetConsumer_ShouldReturnConsumerWithSpecifiedName()
    {
        IConsumer consumer1 = CreateConsumer("consumer1", "topic1", null);
        IConsumer consumer2 = CreateConsumer("consumer2", "topic2", null);
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { consumer1, consumer2 }));

        IConsumer consumer = testingHelper.GetConsumer("consumer2");

        consumer.ShouldBeSameAs(consumer2);
    }

    [Fact]
    public void GetConsumer_ShouldThrowKeyNotFoundException_WhenNoConsumerHasSpecifiedName()
    {
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { CreateConsumer("consumer1", "topic1", null) }));

        Should.Throw<KeyNotFoundException>(() => testingHelper.GetConsumer("consumer2"));
    }

    [Fact]
    public void GetConsumer_ShouldThrowInvalidOperationException_WhenNoConsumerIsRegistered()
    {
        TestTestingHelper testingHelper = CreateTestingHelper();

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.GetConsumer("consumer1"));

        exception.Message.ShouldBe("No consumer found with name 'consumer1'.");
    }

    [Theory]
    [InlineData("topic2")]
    [InlineData("endpoint2")]
    [InlineData("topic3")]
    [InlineData("endpoint3")]
    public void GetConsumerForEndpoint_ShouldReturnConsumerOfMatchingEndpoint(string endpointName)
    {
        IConsumer consumer1 = CreateConsumer("consumer1", "topic1", "endpoint1");
        IConsumer consumer2 = CreateConsumer(
            "consumer2",
            new TestConsumerEndpointConfiguration("topic2")
            {
                FriendlyName = "endpoint2"
            },
            new TestConsumerEndpointConfiguration("topic3")
            {
                FriendlyName = "endpoint3"
            });
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(new ConsumerCollection { consumer1, consumer2 }));

        IConsumer consumer = testingHelper.GetConsumerForEndpoint(endpointName);

        consumer.ShouldBeSameAs(consumer2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetConsumerForEndpoint_ShouldPreferFriendlyNameOverRawName(bool registerFriendlyNameMatchFirst)
    {
        IConsumer friendlyNameConsumer = CreateConsumer("consumer1", "topic1", "shared");
        IConsumer rawNameConsumer = CreateConsumer("consumer2", "shared", "endpoint2");
        TestTestingHelper testingHelper = CreateTestingHelper(
            services => services.AddSingleton<IConsumerCollection>(
                registerFriendlyNameMatchFirst
                    ? new TestConsumerCollection { friendlyNameConsumer, rawNameConsumer }
                    : new TestConsumerCollection { rawNameConsumer, friendlyNameConsumer }));

        IConsumer consumer = testingHelper.GetConsumerForEndpoint("shared");

        consumer.ShouldBeSameAs(friendlyNameConsumer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetConsumerForEndpoint_ShouldThrow_WhenNoConsumerMatchesEndpoint(bool registerConsumers)
    {
        TestTestingHelper testingHelper = registerConsumers
            ? CreateTestingHelper(
                services => services.AddSingleton<IConsumerCollection>(
                    new ConsumerCollection { CreateConsumer("consumer1", "topic1", "endpoint1") }))
            : CreateTestingHelper();

        InvalidOperationException exception = Should.Throw<InvalidOperationException>(() => testingHelper.GetConsumerForEndpoint("topic2"));

        exception.Message.ShouldBe("No consumer found for endpoint 'topic2'.");
    }
}
