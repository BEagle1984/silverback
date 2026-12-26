// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Collections;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Producing;
using Silverback.Messaging.Producing.EndpointResolvers;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Messaging.Producing.Filter;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Serialization;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     The producer configuration.
/// </summary>
public abstract record ProducerEndpointConfiguration : EndpointConfiguration
{
    /// <summary>
    ///     Gets the <see cref="IProducerEndpointResolver" /> to be used to resolve the destination endpoint (e.g. the target topic and
    ///     partition) for the message being produced.
    /// </summary>
    public IProducerEndpointResolver EndpointResolver
    {
        get;
        init
        {
            field = value;

            if (field != null)
                RawName = field.RawName;
        }
    } = NullProducerEndpointResolver.Instance;

    /// <summary>
    ///     Gets the <see cref="IMessageSerializer" /> to be used to serialize the messages being produced.
    ///     The default is the <see cref="JsonMessageSerializer" />.
    /// </summary>
    public IMessageSerializer Serializer { get; init; } = DefaultSerializers.Json;

    /// <summary>
    ///     Gets the message chunking settings. This option can be used to split large messages into smaller chunks.
    ///     The default is <c>null</c>, which means that chunking is disabled.
    /// </summary>
    public ProducerChunkSettings? Chunk { get; init; }

    /// <summary>
    ///     Gets the strategy to be used to produce the messages.
    ///     The default is the <see cref="DefaultProduceStrategy" />.
    /// </summary>
    public IProduceStrategy Strategy { get; init; } = new DefaultProduceStrategy();

    /// <summary>
    ///     Gets the collection of <see cref="IOutboundMessageEnricher" /> to be used to enrich the outbound message.
    /// </summary>
    public IValueReadOnlyCollection<IOutboundMessageEnricher> MessageEnrichers { get; init; } =
        ValueReadOnlyCollection.Empty<IOutboundMessageEnricher>();

    /// <summary>
    ///     Gets the encryption settings to be used to encrypt the messages. The default is <c>null</c>, which means that the messages are
    ///     being sent in clear-text.
    /// </summary>
    public IEncryptionSettings? Encryption { get; init; }

    /// <summary>
    ///     Gets the <see cref="IOutboundMessageFilter" /> to be used to filter out messages that should not be produced.
    /// </summary>
    /// <remarks>
    ///     When the filter is set via
    ///     <see cref="ProducerEndpointConfigurationBuilder{TMessage,TConfiguration,TEndpoint,TBuilder}.Filter{TFilter}()" />, the actual
    ///     filter is resolved from the service provider for each message by the producer pipeline. In that case, the value of this property
    ///     only identifies the filter type and can't be invoked directly.
    /// </remarks>
    public IOutboundMessageFilter? Filter { get; init; }

    /// <summary>
    ///     Gets a value indicating whether the produced messages can be subscribed to.
    ///     The default is <c>false</c>.
    /// </summary>
    public bool EnableSubscribing { get; init; }

    /// <summary>
    ///     Gets the (base) type of the messages being routed via this producer.
    /// </summary>
    internal Type MessageType { get; init; } = typeof(object);

    // The raw name of an endpoint with a dynamic topic can be just a generated placeholder
    internal override string? NameForErrors =>
        EndpointResolver is IDynamicProducerEndpointResolver && MessageType != null && MessageType != typeof(object)
            ? $"{base.NameForErrors} for {MessageType.Name}"
            : base.NameForErrors;

    /// <inheritdoc cref="EndpointConfiguration.ValidateCore" />
    protected override void ValidateCore()
    {
        base.ValidateCore();

        if (EndpointResolver is null or NullProducerEndpointResolver)
        {
            throw new BrokerConfigurationException(
                $"{nameof(EndpointResolver)} is required. Call ProduceTo or UseEndpointResolver to set it.");
        }

        if (Serializer == null)
            throw new BrokerConfigurationException($"{nameof(Serializer)} is required.");

        if (MessageType == null)
            throw new BrokerConfigurationException($"{nameof(MessageType)} is required.");

        if (Strategy == null)
            throw new BrokerConfigurationException($"{nameof(Strategy)} is required.");

        if (Strategy is OutboxProduceStrategy && string.IsNullOrEmpty(FriendlyName))
            throw new BrokerConfigurationException($"{nameof(FriendlyName)} is required when {nameof(Strategy)} is {nameof(OutboxProduceStrategy)}.");

        Chunk?.Validate();
        Encryption?.Validate();
    }
}
