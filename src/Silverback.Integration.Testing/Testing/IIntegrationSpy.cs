// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;

namespace Silverback.Testing;

/// <summary>
///     Monitors and collects all outbound and inbound messages.
/// </summary>
public interface IIntegrationSpy
{
    /// <summary>
    ///     Gets the list of <see cref="IOutboundEnvelope" /> corresponding to all the outbound messages.
    /// </summary>
    /// <remarks>
    ///     The messages produced via <c>RawProduce</c> or <c>RawProduceAsync</c> will not go through the Silverback
    ///     pipeline and will therefore not show up in this collection.
    /// </remarks>
    IReadOnlyList<IOutboundEnvelope> OutboundEnvelopes { get; }

    /// <summary>
    ///     Gets the list of <see cref="IOutboundEnvelope" /> corresponding to all the actual outbound messages
    ///     being produced (these may differ from the <see cref="OutboundEnvelopes" />, e.g. if chunking is applied).
    /// </summary>
    /// <remarks>
    ///     The messages produced via <c>RawProduce</c> or <c>RawProduceAsync</c> will not go through the Silverback
    ///     pipeline and will therefore not show up in this collection.
    /// </remarks>
    IReadOnlyList<IOutboundEnvelope> RawOutboundEnvelopes { get; }

    /// <summary>
    ///     Gets the list of <see cref="IInboundEnvelope" /> corresponding to all the consumed messages that have been
    ///     deserialized, including every message of a batch (except the ones skipped by the endpoint filter).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The envelopes are recorded by the <see cref="InboundSpyBrokerBehavior" /> right before the messages are assigned to a
    ///         sequence (e.g. a batch) and published. An envelope that a custom <see cref="IConsumerBehavior" /> replaces after that point
    ///         is therefore recorded as it was before being replaced.
    ///     </para>
    ///     <para>
    ///         When the <see cref="InboundSpySubscriber" /> is used instead, the messages of a batch are not recorded.
    ///     </para>
    /// </remarks>
    IReadOnlyList<IInboundEnvelope> InboundEnvelopes { get; }
}
