// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Sequences;

/// <inheritdoc cref="SequenceBase{TEnvelope}" />
public abstract class RawSequence : SequenceBase<IInboundEnvelope>
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="RawSequence" /> class.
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
    /// </param>
    /// <param name="streamProvider">
    ///     The <see cref="IMessageStreamProvider" /> to be pushed. A new one will be created if not provided.
    /// </param>
    protected RawSequence(
        string sequenceId,
        ConsumerPipelineContext context,
        bool enforceTimeout = true,
        TimeSpan? timeout = null,
        IMessageStreamProvider? streamProvider = null)
        : base(sequenceId, context, enforceTimeout, timeout, streamProvider)
    {
    }
}
