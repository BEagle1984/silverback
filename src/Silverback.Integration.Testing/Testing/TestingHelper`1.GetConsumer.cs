// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Util;

namespace Silverback.Testing;

/// <content>
///     Implements the <c>GetConsumer</c> methods.
/// </content>
public abstract partial class TestingHelper
{
    /// <inheritdoc cref="ITestingHelper.GetConsumer" />
    public IConsumer GetConsumer(string name) => _consumers?[name] ??
                                                 throw new InvalidOperationException($"No consumer found with name '{name}'.");

    /// <inheritdoc cref="ITestingHelper.GetConsumerForEndpoint" />
    public IConsumer GetConsumerForEndpoint(string endpointName)
    {
        Check.NotNull(endpointName);

        IReadOnlyCollection<IConsumer> consumers = GetConsumers();

        return ConsumerEndpointLookup.FindByName(consumers, endpointName)?.Consumer ??
               GetConsumerForTopic(consumers, endpointName) ??
               throw new InvalidOperationException($"No consumer found for endpoint '{endpointName}'.");
    }

    internal ConsumerEndpointConfiguration? GetConsumerEndpointConfiguration(string endpointName, out bool isSubscribedTopic)
    {
        IReadOnlyCollection<IConsumer> consumers = GetConsumers();
        ConsumerEndpointConfiguration? configuration = ConsumerEndpointLookup.FindByName(consumers, endpointName)?.EndpointConfiguration;
        isSubscribedTopic = configuration == null && GetConsumerForTopic(consumers, endpointName) != null;

        return configuration;
    }

    // Overridden by the helper of each broker, since the topics and the topic patterns depend on it
    internal virtual IConsumer? GetConsumerForTopic(IReadOnlyCollection<IConsumer> consumers, string topic) => null;

    /// <summary>
    ///     Returns the <see cref="ConsumerEndpointConfiguration" /> for the specified endpoint.
    /// </summary>
    /// <param name="endpointName">
    ///     The endpoint name. It could be either the friendly name or the raw name, which isn't the topic name if the endpoint subscribes
    ///     multiple topics, a static partition or a shared subscription. An endpoint with the specified friendly name takes precedence
    ///     over an endpoint with the specified raw name.
    /// </param>
    /// <returns>
    ///     The <see cref="ConsumerEndpointConfiguration" />, or <c>null</c> if no endpoint matches.
    /// </returns>
    protected ConsumerEndpointConfiguration? GetConsumerEndpointConfiguration(string endpointName) =>
        ConsumerEndpointLookup.FindByName(GetConsumers(), endpointName)?.EndpointConfiguration;

    private IReadOnlyCollection<IConsumer> GetConsumers() => _consumers == null ? [] : [.. _consumers];
}
