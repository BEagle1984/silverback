// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Broker;

// Finds the endpoint by, in order of precedence: friendly name, raw name, subscribed topic, matching topic pattern
internal static class ConsumerEndpointLookup
{
    // The way a topic pattern is matched can depend on the consumer configuration, so isMatchingPattern receives the consumer too
    public static ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>? Find<TConsumer, TEndpointConfiguration>(
        IEnumerable<TConsumer> consumers,
        Func<TConsumer, IEnumerable<TEndpointConfiguration>> getEndpointConfigurations,
        string endpointName,
        string topic,
        Func<TEndpointConfiguration, string, bool> isSubscribed,
        Func<TConsumer, TEndpointConfiguration, string, bool> isMatchingPattern)
        where TConsumer : IConsumer
        where TEndpointConfiguration : ConsumerEndpointConfiguration
    {
        List<ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>> endpoints = GetEndpoints(consumers, getEndpointConfigurations);

        ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>? namedEndpoint = FindByName(endpoints, endpointName);

        if (namedEndpoint != null)
            return namedEndpoint;

        ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>? subscribingEndpoint =
            endpoints.FirstOrDefault(endpoint => isSubscribed(endpoint.EndpointConfiguration, topic)) ??
            endpoints.FirstOrDefault(endpoint => isMatchingPattern(endpoint.Consumer, endpoint.EndpointConfiguration, topic));

        return subscribingEndpoint == null ? null : subscribingEndpoint with { Topic = topic };
    }

    // The names don't depend on the broker, unlike the topics
    public static ConsumerEndpointMatch<IConsumer, ConsumerEndpointConfiguration>? FindByName(
        IEnumerable<IConsumer> consumers,
        string endpointName) =>
        FindByName(GetEndpoints(consumers, consumer => consumer.EndpointsConfiguration), endpointName);

    private static ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>? FindByName<TConsumer, TEndpointConfiguration>(
        List<ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>> endpoints,
        string endpointName)
        where TConsumer : IConsumer
        where TEndpointConfiguration : ConsumerEndpointConfiguration =>
        endpoints.FirstOrDefault(endpoint => endpoint.EndpointConfiguration.FriendlyName == endpointName) ??
        endpoints.FirstOrDefault(endpoint => endpoint.EndpointConfiguration.RawName == endpointName);

    private static List<ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>> GetEndpoints<TConsumer, TEndpointConfiguration>(
        IEnumerable<TConsumer> consumers,
        Func<TConsumer, IEnumerable<TEndpointConfiguration>> getEndpointConfigurations)
        where TConsumer : IConsumer
        where TEndpointConfiguration : ConsumerEndpointConfiguration =>
    [
        .. consumers.SelectMany(consumer => getEndpointConfigurations(consumer)
            .Select(configuration => new ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>(consumer, configuration)))
    ];
}
