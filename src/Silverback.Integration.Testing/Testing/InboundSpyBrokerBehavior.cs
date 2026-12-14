// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Util;

namespace Silverback.Testing;

/// <summary>
///     Added to the consumer pipeline right before the <see cref="SequencerConsumerBehavior" />, forwards the deserialized
///     <see cref="IInboundEnvelope" /> to the <see cref="IIntegrationSpy" />.
/// </summary>
public class InboundSpyBrokerBehavior : IConsumerBehavior
{
    private readonly IntegrationSpy _integrationSpy;

    /// <summary>
    ///     Initializes a new instance of the <see cref="InboundSpyBrokerBehavior" /> class.
    /// </summary>
    /// <param name="integrationSpy">
    ///     The <see cref="IntegrationSpy" />.
    /// </param>
    public InboundSpyBrokerBehavior(IntegrationSpy integrationSpy)
    {
        _integrationSpy = Check.NotNull(integrationSpy);
    }

    /// <inheritdoc cref="ISorted.SortIndex" />
    public int SortIndex => BrokerBehaviorsSortIndexes.Consumer.Sequencer - 1;

    /// <inheritdoc cref="IConsumerBehavior.HandleAsync" />
    public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
    {
        Check.NotNull(context);
        Check.NotNull(next);

        // Skip the messages rejected by the endpoint filter, which aren't delivered to the subscribers, like the subscriber-based spy does
        // (see InboundSpySubscriber). The outbound spy records the filtered messages instead.
        if (context.Envelope is IInboundEnvelope inboundEnvelope and not InboundEnvelope { IsFiltered: true })
            _integrationSpy.AddInboundEnvelope(inboundEnvelope);

        return next(context, cancellationToken);
    }
}
