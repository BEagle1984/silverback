// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.IO;
using Silverback.Messaging.Broker;
using Silverback.Util;

namespace Silverback.Messaging.Messages;

/// <inheritdoc cref="IInboundEnvelope" />
internal record InboundEnvelope : BrokerEnvelope, IInboundEnvelope
{
    public InboundEnvelope(
        Stream? rawMessage,
        IReadOnlyCollection<MessageHeader>? headers,
        ConsumerEndpoint endpoint,
        IConsumer consumer,
        IBrokerMessageIdentifier brokerMessageIdentifier)
        : this(null, rawMessage, headers, endpoint, consumer, brokerMessageIdentifier)
    {
        IsDeserialized = false;
    }

    public InboundEnvelope(IInboundEnvelope envelope, object? message)
        : this(
            message,
            envelope.RawMessage,
            envelope.Headers,
            envelope.Endpoint,
            envelope.Consumer,
            envelope.BrokerMessageIdentifier)
    {
    }

    public InboundEnvelope(
        object? message,
        Stream? rawMessage,
        IReadOnlyCollection<MessageHeader>? headers,
        ConsumerEndpoint endpoint,
        IConsumer consumer,
        IBrokerMessageIdentifier brokerMessageIdentifier)
        : base(message, rawMessage, headers)
    {
        Endpoint = Check.NotNull(endpoint);
        Consumer = Check.NotNull(consumer);
        BrokerMessageIdentifier = Check.NotNull(brokerMessageIdentifier);
        IsDeserialized = true;
    }

    public ConsumerEndpoint Endpoint { get; }

    public IConsumer Consumer { get; }

    public IBrokerMessageIdentifier BrokerMessageIdentifier { get; }

    // Core caches the subscribers by envelope type, so the deserialized message is wrapped in a new envelope instead of being set here
    public bool IsDeserialized { get; }

    public override bool IsTombstone => IsDeserialized ? base.IsTombstone : RawMessage is null;

    // Set by the FilterConsumerBehavior when the endpoint filter rejects the message, which is then skipped like a message that no
    // subscriber handles (see PublisherConsumerBehavior and SequenceBase)
    internal bool IsFiltered { get; set; }

    public IInboundEnvelope CloneReplacingRawMessage(Stream? newRawMessage) => this with
    {
        RawMessage = newRawMessage,
        Headers = [.. Headers]
    };
}
