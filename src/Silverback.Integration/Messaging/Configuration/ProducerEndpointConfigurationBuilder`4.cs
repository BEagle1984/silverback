// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Silverback.Collections;
using Silverback.Messaging.Encryption;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Messaging.Producing.Filter;
using Silverback.Messaging.Producing.TransactionalOutbox;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Messaging.Serialization;
using Silverback.Util;

namespace Silverback.Messaging.Configuration;

/// <summary>
///     Builds the <see cref="ProducerEndpointConfiguration" />.
/// </summary>
/// <typeparam name="TMessage">
///     The type of the messages being produced.
/// </typeparam>
/// <typeparam name="TConfiguration">
///     The type of the configuration being built.
/// </typeparam>
/// <typeparam name="TEndpoint">
///     The type of the endpoint.
/// </typeparam>
/// <typeparam name="TBuilder">
///     The actual builder type.
/// </typeparam>
[SuppressMessage("Design", "CA1005:Avoid excessive parameters on generic types", Justification = "Not instantiated directly")]
public abstract partial class ProducerEndpointConfigurationBuilder<TMessage, TConfiguration, TEndpoint, TBuilder>
    : EndpointConfigurationBuilder<TMessage, TConfiguration, TBuilder>
    where TConfiguration : ProducerEndpointConfiguration<TEndpoint>
    where TEndpoint : ProducerEndpoint
    where TBuilder : ProducerEndpointConfigurationBuilder<TMessage, TConfiguration, TEndpoint, TBuilder>
{
    private readonly List<IOutboundMessageEnricher> _messageEnrichers = [];

    private IMessageSerializer? _serializer;

    private IProduceStrategy? _strategy;

    private int? _chunkSize;

    private bool? _alwaysAddChunkHeaders;

    private IEncryptionSettings? _encryptionSettings;

    private IOutboundMessageFilter? _filter;

    private bool? _enableSubscribing;

    /// <summary>
    ///     Initializes a new instance of the <see cref="ProducerEndpointConfigurationBuilder{TMessage,TConfiguration,TEndpoint,TBuilder}" /> class.
    /// </summary>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" />.
    /// </param>
    /// <param name="friendlyName">
    ///     An optional friendly to be shown in the human-targeted output (e.g. logs, health checks result, etc.).
    /// </param>
    protected ProducerEndpointConfigurationBuilder(IServiceProvider serviceProvider, string? friendlyName)
        : base(serviceProvider, friendlyName)
    {
        // Initialize default serializer according to TMessage type parameter
        if (typeof(IBinaryMessage).IsAssignableFrom(typeof(TMessage)))
            ProduceBinaryMessages();
        else if (typeof(StringMessage).IsAssignableFrom(typeof(TMessage)))
            ProduceStrings();
        else if (typeof(RawMessage).IsAssignableFrom(typeof(TMessage)))
            ProduceRaw();
        else
            SerializeAsJson();
    }

    /// <summary>
    ///     Specifies the strategy to be used to produce the messages.
    /// </summary>
    /// <param name="strategy">
    ///     The <see cref="IProduceStrategy" />.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder UseStrategy(IProduceStrategy strategy)
    {
        _strategy = Check.NotNull(strategy);
        return This;
    }

    /// <summary>
    ///     Specifies that the <see cref="DefaultProduceStrategy" /> has to be used, producing directly to the message broker.
    /// </summary>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder ProduceDirectly()
    {
        _strategy = new DefaultProduceStrategy();
        return This;
    }

    /// <summary>
    ///     Specifies that the <see cref="OutboxProduceStrategy" /> has to be used, storing the messages into the transactional outbox table.
    ///     The operation is therefore included in the database transaction applying the message side effects to the local database.
    ///     The <see cref="IOutboxWorker" /> takes care of asynchronously sending the messages to the message broker.
    /// </summary>
    /// <param name="settingsBuilderFunc">
    ///     A <see cref="Func{T}" /> that takes the <see cref="OutboxSettingsBuilder" /> and configures it.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder StoreToOutbox(Func<OutboxSettingsBuilder, IOutboxSettingsImplementationBuilder> settingsBuilderFunc)
    {
        Check.NotNull(settingsBuilderFunc);

        return StoreToOutbox(settingsBuilderFunc.Invoke(new OutboxSettingsBuilder()).Build());
    }

    /// <summary>
    ///     Specifies that the <see cref="OutboxProduceStrategy" /> has to be used, storing the messages into the transactional outbox table.
    ///     The operation is therefore included in the database transaction applying the message side effects to the local database.
    ///     The <see cref="IOutboxWorker" /> takes care of asynchronously sending the messages to the message broker.
    /// </summary>
    /// <param name="settings">
    ///     The outbox settings.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder StoreToOutbox(OutboxSettings settings)
    {
        Check.NotNull(settings);
        settings.Validate();

        _strategy = new OutboxProduceStrategy(settings);
        return This;
    }

    /// <summary>
    ///     Enables chunking, splitting the larger messages into smaller chunks.
    /// </summary>
    /// <param name="chunkSize">
    ///     The maximum chunk size in bytes. Must be greater than or equal to 1.
    /// </param>
    /// <param name="alwaysAddHeaders">
    ///     A value indicating whether the <c>x-chunk-index</c> and related headers have to be added to the produced message in any case,
    ///     even if its size doesn't exceed the single chunk size. The default is <c>true</c>.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder EnableChunking(int chunkSize, bool alwaysAddHeaders = true)
    {
        if (chunkSize < 1)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "chunkSize must be greater than or equal to 1.");

        _chunkSize = chunkSize;
        _alwaysAddChunkHeaders = alwaysAddHeaders;

        return This;
    }

    /// <summary>
    ///     Adds the specified message enricher.
    /// </summary>
    /// <param name="enricher">
    ///     The <see cref="IOutboundMessageEnricher" /> to be added.
    /// </param>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder AddMessageEnricher(IOutboundMessageEnricher enricher)
    {
        _messageEnrichers.Add(Check.NotNull(enricher));
        return This;
    }

    /// <summary>
    ///     Enable subscribing to the produced messages.
    /// </summary>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder EnableSubscribing()
    {
        _enableSubscribing = true;
        return This;
    }

    /// <summary>
    ///     Disable subscribing to the produced messages.
    /// </summary>
    /// <returns>
    ///     The endpoint builder so that additional calls can be chained.
    /// </returns>
    public TBuilder DisableSubscribing()
    {
        _enableSubscribing = false;
        return This;
    }

    /// <inheritdoc cref="EndpointConfigurationBuilder{TMessage,TConfiguration,TBuilder}.Build" />
    public sealed override TConfiguration Build()
    {
        TConfiguration configuration = base.Build();

        configuration = configuration with
        {
            // The constructor always sets the serializer, according to TMessage
            Serializer = _serializer!,
            MessageType = typeof(TMessage),
            Strategy = _strategy ?? configuration.Strategy,
            Chunk = _chunkSize == null
                ? configuration.Chunk
                : new ProducerChunkSettings
                {
                    Size = _chunkSize.Value,
                    AlwaysAddHeaders = _alwaysAddChunkHeaders ?? true
                },
            MessageEnrichers = _messageEnrichers.Union(configuration.MessageEnrichers).AsValueReadOnlyCollection(),
            Encryption = _encryptionSettings ?? configuration.Encryption,
            Filter = _filter ?? configuration.Filter,
            EnableSubscribing = _enableSubscribing ?? configuration.EnableSubscribing
        };

        configuration.Validate();

        return configuration;
    }
}
