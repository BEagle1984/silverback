// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Sequences;

/// <inheritdoc cref="SequenceBase{TEnvelope}" />
public abstract class Sequence : SequenceBase<IInboundEnvelope>
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="Sequence" /> class.
    /// </summary>
    /// <param name="sequenceId">
    ///     The identifier that is used to match the consumed messages with their belonging sequence.
    /// </param>
    /// <param name="context">
    ///     The current <see cref="ConsumerPipelineContext" />, assuming that it will be the one from which the
    ///     sequence gets published via the message bus.
    /// </param>
    /// <param name="enforceTimeout">
    ///     A value indicating whether the timeout has to be enforced.
    /// </param>
    /// <param name="timeout">
    ///     The timeout after which the incomplete sequence is aborted, measured from its latest message. Must be greater than zero and
    ///     less than or equal to <see cref="int.MaxValue" /> milliseconds. The default is 30 minutes, regardless of the endpoint.
    ///     With MQTT, an incomplete sequence holds back the acknowledgment of all the messages received after its first one.
    /// </param>
    /// <param name="trackIdentifiers">
    ///     Specifies whether the message identifiers have to be collected, in order to be used for the commit
    ///     later on.
    /// </param>
    protected Sequence(
        string sequenceId,
        ConsumerPipelineContext context,
        bool enforceTimeout = true,
        TimeSpan? timeout = null,
        bool trackIdentifiers = true)
        : base(sequenceId, context, enforceTimeout, timeout, trackIdentifiers: trackIdentifiers)
    {
    }

    /// <summary>
    ///     Initializes a new instance of the <see cref="Sequence" /> class, pushing the specified stream provider.
    /// </summary>
    /// <param name="sequenceId">
    ///     The identifier that is used to match the consumed messages with their belonging sequence.
    /// </param>
    /// <param name="context">
    ///     The current <see cref="ConsumerPipelineContext" />, assuming that it will be the one from which the
    ///     sequence gets published via the message bus.
    /// </param>
    /// <param name="enforceTimeout">
    ///     A value indicating whether the timeout has to be enforced.
    /// </param>
    /// <param name="streamProvider">
    ///     The <see cref="IMessageStreamProvider" /> to be pushed.
    /// </param>
    /// <param name="trackIdentifiers">
    ///     Specifies whether the message identifiers have to be collected, in order to be used for the commit
    ///     later on.
    /// </param>
    private protected Sequence(
        string sequenceId,
        ConsumerPipelineContext context,
        bool enforceTimeout,
        IMessageStreamProvider streamProvider,
        bool trackIdentifiers)
        : base(sequenceId, context, enforceTimeout, streamProvider: streamProvider, trackIdentifiers: trackIdentifiers)
    {
    }
}
