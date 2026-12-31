// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Headers;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <inheritdoc cref="Consumer{TIdentifier}" />
public class MqttConsumer : Consumer<MqttMessageIdentifier>, IChunkAssemblingConsumer
{
    private readonly ISilverbackLogger<MqttConsumer> _logger;

    private readonly ConsumerChannelsManager _channelsManager;

    private readonly MqttConsumerEndpointsCache _endpointsCache;

    private bool _isDisposed;

    private bool _isSubscribed;

    /// <summary>
    ///     Initializes a new instance of the <see cref="MqttConsumer" /> class.
    /// </summary>
    /// <param name="name">
    ///     The consumer identifier.
    /// </param>
    /// <param name="client">
    ///     The <see cref="IMqttClientWrapper" />.
    /// </param>
    /// <param name="configuration">
    ///     The <see cref="MqttClientConfiguration" /> with only the consumer endpoints.
    /// </param>
    /// <param name="behaviorsProvider">
    ///     The <see cref="IBrokerBehaviorsProvider{TBehavior}" />.
    /// </param>
    /// <param name="serviceProvider">
    ///     The <see cref="IServiceProvider" /> to be used to resolve the necessary services.
    /// </param>
    /// <param name="logger">
    ///     The <see cref="ISilverbackLogger{TCategoryName}" />.
    /// </param>
    public MqttConsumer(
        string name,
        IMqttClientWrapper client,
        MqttClientConfiguration configuration,
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider,
        IServiceProvider serviceProvider,
        ISilverbackLogger<MqttConsumer> logger)
        : base(
            name,
            client,
            Check.NotNull(configuration).ConsumerEndpoints,
            behaviorsProvider,
            serviceProvider,
            logger)
    {
        Client = Check.NotNull(client);
        Configuration = Check.NotNull(configuration);
        _logger = Check.NotNull(logger);

        _channelsManager = new ConsumerChannelsManager(this, serviceProvider.GetRequiredService<ICustomHeadersMappings>(), logger);
        _endpointsCache = new MqttConsumerEndpointsCache(client.Configuration);

        Client.Initialized.AddHandler(OnClientInitializedAsync);
        Client.Connected.AddHandler(OnClientConnectedAsync);
        Client.Subscribed.AddHandler(OnClientSubscribedAsync);
        Client.ConnectionClosing.AddHandler(OnClientConnectionClosingAsync);
        Client.SessionOpening.AddHandler(OnClientSessionOpeningAsync);
        Client.ConnectionLost.AddHandler(OnClientConnectionLostAsync);

        if (configuration.IsAcknowledgingBatches)
            _logger.LogBatchProcessingEnabled(this);
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.Client" />
    public new IMqttClientWrapper Client { get; }

    /// <summary>
    ///     Gets the client configuration.
    /// </summary>
    public MqttClientConfiguration Configuration { get; }

    /// <inheritdoc cref="Consumer{TIdentifier}.EndpointsConfiguration" />
    public new IReadOnlyCollection<MqttConsumerEndpointConfiguration> EndpointsConfiguration => Configuration.ConsumerEndpoints;

    /// <inheritdoc cref="IChunkAssemblingConsumer.AlwaysBuffersChunks" />
    bool IChunkAssemblingConsumer.AlwaysBuffersChunks => true;

    /// <inheritdoc cref="IChunkAssemblingConsumer.GetChunkedMessageKey" />
    ChunkedMessageKey? IChunkAssemblingConsumer.GetChunkedMessageKey(IInboundEnvelope envelope)
    {
        string? key = envelope.Headers.GetValue(MqttMessageHeaders.ChunkMessageId) ??
                      envelope.Headers.GetValue(DefaultMessageHeaders.MessageKey);

        // Without any key, the message key is set to the identifier of the message (see HandleMessageAsync)
        return key == null || key == ((MqttMessageIdentifier)envelope.BrokerMessageIdentifier).MessageId
            ? null
            : new ChunkedMessageKey(((MqttConsumerEndpoint)envelope.Endpoint).Topic, key);
    }

    /// <inheritdoc cref="IChunkAssemblingConsumer.GroupChunks" />
    IReadOnlyCollection<IBrokerMessageIdentifier> IChunkAssemblingConsumer.GroupChunks(
        IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers) =>
        brokerMessageIdentifiers;

    internal async Task<ConsumerPipelineContext> HandleMessageAsync(ConsumedApplicationMessage message, ISequenceStore sequenceStore)
    {
        // Reserve room for the message key, response topic and correlation data headers
        MessageHeaderCollection headers = Configuration.AreHeadersSupported && message.ApplicationMessage.UserProperties != null
            ? message.ApplicationMessage.UserProperties.ToSilverbackHeaders(3)
            : new MessageHeaderCollection(3);

        MqttConsumerEndpoint endpoint = _endpointsCache.GetEndpoint(message.ApplicationMessage.Topic);

        // The message key is also used to produce the message again, e.g. by the move policy (see GetChunkedMessageKey for how the received
        // chunks are matched)
        headers.AddIfNotExists(DefaultMessageHeaders.MessageKey, headers.GetValue(MqttMessageHeaders.ChunkMessageId) ?? message.Id);

        if (message.ApplicationMessage.ResponseTopic != null)
            headers.AddIfNotExists(MqttMessageHeaders.ResponseTopic, message.ApplicationMessage.ResponseTopic);

        if (message.ApplicationMessage.CorrelationData != null)
            headers.AddIfNotExists(MqttMessageHeaders.CorrelationData, message.ApplicationMessage.CorrelationData.ToBase64String());

        return await HandleMessageAsync(
                message.ApplicationMessage.Payload.ToArray(),
                headers,
                endpoint,
                new MqttMessageIdentifier(Configuration.ClientId, message.Id),
                sequenceStore)
            .ConfigureAwait(false);
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.StartCoreAsync()" />
    protected override ValueTask StartCoreAsync()
    {
        // Resuming on a live connection doesn't raise the Connected event, which would otherwise restore the status
        // (restored before reading, otherwise a buffered message could be consumed while the status is still Stopped)
        // The native client connects before the topics are subscribed and disconnects before the loss of the connection is handled:
        // if the subscription is still pending or the connection was lost, the Subscribed event restores the status
        if (_isSubscribed && Client.IsConnected)
            SetConnectedStatusIfStarted();

        _channelsManager.StartReading();

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.StopCoreAsync()" />
    protected override ValueTask StopCoreAsync()
    {
        _channelsManager.StopReading();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.WaitUntilConsumingStoppedCoreAsync" />
    protected override async ValueTask WaitUntilConsumingStoppedCoreAsync() => await _channelsManager.Stopping.ConfigureAwait(false);

    /// <inheritdoc cref="Consumer{TIdentifier}.CommitCoreAsync" />
    protected override ValueTask CommitCoreAsync(IReadOnlyCollection<MqttMessageIdentifier> brokerMessageIdentifiers)
    {
        // Already resolved, unless committed by other code than the pipeline. The channels manager sends the acknowledgments in the
        // background, in the order in which the messages were received.
        _channelsManager.TryResolve(Check.NotNull(brokerMessageIdentifiers));

        return default;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.RollbackCoreAsync" />
    protected override ValueTask RollbackCoreAsync(IReadOnlyCollection<MqttMessageIdentifier> brokerMessageIdentifiers)
    {
        _channelsManager.Rollback(Check.NotNull(brokerMessageIdentifiers));

        return default;
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.Dispose(bool)" />
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing || _isDisposed)
            return;

        _isDisposed = true;

        _channelsManager.Dispose();

        Client.Initialized.RemoveHandler(OnClientInitializedAsync);
        Client.Connected.RemoveHandler(OnClientConnectedAsync);
        Client.Subscribed.RemoveHandler(OnClientSubscribedAsync);
        Client.ConnectionClosing.RemoveHandler(OnClientConnectionClosingAsync);
        Client.SessionOpening.RemoveHandler(OnClientSessionOpeningAsync);
        Client.ConnectionLost.RemoveHandler(OnClientConnectionLostAsync);
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.WaitUntilProcessingCompletedCoreAsync" />
    private protected override async ValueTask WaitUntilProcessingCompletedCoreAsync() =>
        await _channelsManager.StoppedProcessing.ConfigureAwait(false);

    // The native client connects in the background, before or after the client is initialized: the consumer is started by the last one
    private ValueTask OnClientInitializedAsync(BrokerClient client) => Client.IsConnected ? StartByConnectionAsync() : ValueTask.CompletedTask;

    private ValueTask OnClientConnectedAsync(BrokerClient client) =>
        Client.Status == ClientStatus.Initialized ? StartByConnectionAsync() : ValueTask.CompletedTask;

    private ValueTask OnClientSubscribedAsync(BrokerClient client)
    {
        Client.SubscribedTopicsFilters.ForEach(topicFilter => _logger.LogConsumerSubscribed(topicFilter.Topic, this));

        _isSubscribed = true;

        // The consumer isn't ready until now: the broker doesn't deliver what is published before the subscription
        SetConnectedStatusIfStarted();

        return ValueTask.CompletedTask;
    }

    // The Disconnecting handler stopped the consumer and waited for its processing already
    private async ValueTask OnClientConnectionClosingAsync(BrokerClient client) =>
        await _channelsManager.CloseSessionAsync(RevertConnectedStatus).ConfigureAwait(false);

    private ValueTask OnClientSessionOpeningAsync(int sessionNumber)
    {
        _isSubscribed = false;
        _channelsManager.OpenSession(sessionNumber);

        return ValueTask.CompletedTask;
    }

    // The client waits for the processing before connecting again, for the messages delivered again not to be processed twice at the same time
    private async ValueTask OnClientConnectionLostAsync(int sessionNumber)
    {
        if (_channelsManager.EndSession(sessionNumber) is not { } session)
            return;

        // Only if it wasn't started again in the meantime: its channels are then read once the next session is opened
        await StopCoreAsync(waitUntilStopped: false, session.ProcessingToken).ConfigureAwait(false);
        await _channelsManager.DiscardSessionAsync(session, RevertConnectedStatus).ConfigureAwait(false);
    }
}
