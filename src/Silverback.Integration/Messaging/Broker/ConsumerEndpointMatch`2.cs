// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Configuration;

namespace Silverback.Messaging.Broker;

// The topic is set only when the endpoint was found by one of its topics: a friendly name or raw name refers to the whole endpoint
internal sealed record ConsumerEndpointMatch<TConsumer, TEndpointConfiguration>(
    TConsumer Consumer,
    TEndpointConfiguration EndpointConfiguration,
    string? Topic = null)
    where TConsumer : IConsumer
    where TEndpointConfiguration : ConsumerEndpointConfiguration;
