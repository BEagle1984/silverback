// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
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

    private readonly ConcurrentDictionary<string, ConsumedApplicationMessage> _inProcessingMessages = new();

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
        Client.ConnectionClosed.AddHandler(OnClientConnectionClosedAsync);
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
        IReadOnlyCollection<IBrokerMessageIdentifier> brokerMessageIdentifiers)
    {
        List<ConsumedApplicationMessage> chunks = [];

        foreach (MqttMessageIdentifier identifier in brokerMessageIdentifiers.Cast<MqttMessageIdentifier>())
        {
            if (_inProcessingMessages.TryGetValue(identifier.MessageId, out ConsumedApplicationMessage? chunk))
                chunks.Add(chunk);
        }

        if (chunks.Count > 0)
            chunks[0].Channel.SetChunks(chunks);

        return brokerMessageIdentifiers;
    }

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

        // The same message is added again when it's replayed, after a rollback or a stop
        _inProcessingMessages[message.Id] = message;

        return await HandleMessageAsync(
                message.ApplicationMessage.Payload.ToArray(),
                headers,
                endpoint,
                new MqttMessageIdentifier(Configuration.ClientId, message.Id),
                sequenceStore)
            .ConfigureAwait(false);
    }

    // Called by the MqttMessageIdentifiersTracker when the message is added to a sequence, which then commits or rolls it back
    internal bool TryMarkTracked(MqttMessageIdentifier identifier)
    {
        if (identifier.ClientId != Configuration.ClientId ||
            !_inProcessingMessages.TryGetValue(identifier.MessageId, out ConsumedApplicationMessage? message))
        {
            return false;
        }

        message.Channel.MarkTracked(message);
        return true;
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
    protected override async ValueTask CommitCoreAsync(IReadOnlyCollection<MqttMessageIdentifier> brokerMessageIdentifiers)
    {
        // Acknowledged in the order they were received. The messages processed in parallel, or skipped while a batch was pending, are
        // acknowledged out of order with respect to the other messages, which the brokers accept since each acknowledgment carries its
        // packet identifier.
        List<ConsumedApplicationMessage> consumedMessages = PullPendingConsumedMessages(brokerMessageIdentifiers);

        // Marked before acknowledging the first one, since a rollback (e.g. of a sequence that failed earlier) mustn't replay them. The
        // messages already scheduled for replay are left pending: they are processed and committed again by the replay.
        bool[] isAcknowledged = [.. consumedMessages.Select(message => message.Channel.BeginAcknowledgment(message))];

        for (int i = 0; i < consumedMessages.Count; i++)
        {
            ConsumedApplicationMessage consumedMessage = consumedMessages[i];

            if (!isAcknowledged[i])
                continue;

            try
            {
                // The end of the session waits for the processing, but not for a commit made by other code: a delivery of the session that
                // ended while a previous acknowledgment was in progress is replayed by the broker, and mustn't be acknowledged on the new
                // connection
                if (consumedMessage.Channel.IsPending(consumedMessage))
                    await AcknowledgeAsync(consumedMessage).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                HandleAcknowledgeFailure(consumedMessages.Where((_, index) => index >= i && isAcknowledged[index]), ex);
                throw;
            }

            consumedMessage.Channel.Acknowledged(consumedMessage);
        }
    }

    /// <inheritdoc cref="Consumer{TIdentifier}.RollbackCoreAsync" />
    protected override ValueTask RollbackCoreAsync(IReadOnlyCollection<MqttMessageIdentifier> brokerMessageIdentifiers)
    {
        foreach (IGrouping<ConsumerChannel, ConsumedApplicationMessage> channelMessages in PullPendingConsumedMessages(brokerMessageIdentifiers)
                     .GroupBy(message => message.Channel))
        {
            _channelsManager.Rollback(channelMessages.Key, [.. channelMessages]);
        }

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
        Client.ConnectionClosed.RemoveHandler(OnClientConnectionClosedAsync);
        Client.SessionOpening.RemoveHandler(OnClientSessionOpeningAsync);
        Client.ConnectionLost.RemoveHandler(OnClientConnectionLostAsync);

        // The ConnectionClosing handler isn't removed: the client can still be connected, or disconnecting, and its disconnection waits for
        // the messages being received, which nobody else would release
    }

    private static void HandleAcknowledgeFailure(IEnumerable<ConsumedApplicationMessage> consumedMessages, Exception exception)
    {
        // A delivery can't be acknowledged twice and only a new connection replays it: the failure must stop the channel reader
        // like a fatal error, even if an error policy handles it, or the reader would wait forever. Wrapped because the reader
        // would mistake an acknowledgment timeout for a cancellation and exit without disconnecting.
        MqttAcknowledgeException acknowledgeException = new("The message couldn't be acknowledged.", exception);
        ChannelIncarnation? incarnation = null;
        bool isObservedByReader = false;

        // Checked and faulted atomically, since the reader can move past the message at any time
        foreach (ConsumedApplicationMessage consumedMessage in consumedMessages)
        {
            isObservedByReader |= consumedMessage.Channel.FailAcknowledgment(consumedMessage, acknowledgeException);
            incarnation ??= consumedMessage.Incarnation;
        }

        // The reader isn't waiting for the messages of a sequence it moved past: request the stop directly
        if (!isObservedByReader)
            incarnation?.RequestStop();
    }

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

    private ValueTask OnClientConnectionClosingAsync(BrokerClient client)
    {
        // Release pending writes before MQTTnet waits for its message-received callback to finish. Not earlier: until then a callback can fail
        // and leave the client connected.
        _channelsManager.CompleteAll();

        return ValueTask.CompletedTask;
    }

    // The Disconnecting handler stopped the consumer and waited for its processing already
    private ValueTask OnClientConnectionClosedAsync(BrokerClient client)
    {
        _channelsManager.CloseSession(OnMessagesDiscarded);

        return ValueTask.CompletedTask;
    }

    private ValueTask OnClientSessionOpeningAsync(int sessionNumber)
    {
        _isSubscribed = false;
        _channelsManager.OpenSession(sessionNumber);

        return ValueTask.CompletedTask;
    }

    // The client waits for the processing before connecting again, for the messages delivered again not to be processed twice at the same time
    private async ValueTask OnClientConnectionLostAsync(int sessionNumber)
    {
        if (!_channelsManager.TryEndSession(sessionNumber, out CancellationToken processingToken, out Task processing))
            return;

        // Only if it wasn't started again in the meantime: its channels are then read once the next session is opened
        await StopCoreAsync(waitUntilStopped: false, processingToken).ConfigureAwait(false);
        await processing.ConfigureAwait(false);

        _channelsManager.DiscardEndedSession(OnMessagesDiscarded);
    }

    private void OnMessagesDiscarded()
    {
        _inProcessingMessages.Clear();
        RevertConnectedStatus();
    }

    private List<ConsumedApplicationMessage> PullPendingConsumedMessages(IReadOnlyCollection<MqttMessageIdentifier> brokerMessageIdentifiers)
    {
        Check.NotNull(brokerMessageIdentifiers);

        List<ConsumedApplicationMessage> messages = new(brokerMessageIdentifiers.Count);

        foreach (MqttMessageIdentifier identifier in brokerMessageIdentifiers)
        {
            if (!_inProcessingMessages.TryGetValue(identifier.MessageId, out ConsumedApplicationMessage? message))
                continue;

            IReadOnlyList<ConsumedApplicationMessage> chunks = message.Channel.GetChunks(message);

            // All the chunks are pulled by whoever pulls the first one
            if (!_inProcessingMessages.TryRemove(chunks[0].Id, out _))
                continue;

            foreach (ConsumedApplicationMessage chunk in chunks)
            {
                _inProcessingMessages.TryRemove(chunk.Id, out _);
                messages.Add(chunk);
            }
        }

        messages.Sort((x, y) => x.Position.CompareTo(y.Position));
        return messages;
    }

    private async Task AcknowledgeAsync(ConsumedApplicationMessage consumedMessage)
    {
        // Recovery waits for this delivery before reconnecting; leave it unacknowledged for broker replay
        if (!Client.IsConnected)
            return;

        CheckAcknowledgment(consumedMessage);

        try
        {
            using CancellationTokenSource cancellationTokenSource = new(Configuration.AcknowledgmentTimeout);
            await consumedMessage.AcknowledgeAsync(cancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Preserve fatal QoS 2 acknowledgment errors, unless the transport was lost: either the client noticed it already or the failure
            // is a communication error, possibly raised before the client noticed it. The delivery is then replayed by the broker when the
            // session is resumed, while stopping the consumer would leave it disconnected.
            if (consumedMessage.ApplicationMessage.QualityOfServiceLevel == MqttQualityOfServiceLevel.ExactlyOnce &&
                Client.IsConnected &&
                ex is not MqttCommunicationException)
            {
                throw;
            }

            _logger.LogAcknowledgeFailed(consumedMessage, this, ex);
        }
    }

    // The message is acknowledged in any case: the ledger only observes
    private void CheckAcknowledgment(ConsumedApplicationMessage consumedMessage)
    {
        // Not looked up in the ledger, which doesn't tell a resolved delivery from an unknown one
        if (!consumedMessage.Delivery!.IsResolved)
        {
            _logger.LogDeliveryCheckFailed(
                $"The message {consumedMessage.Id} is being acknowledged by {DisplayName} without being resolved.");
        }

        if (!consumedMessage.TryRecordAcknowledgment())
        {
            _logger.LogDeliveryCheckFailed(
                $"The message {consumedMessage.Id} is being acknowledged by {DisplayName} more than once.");
        }
    }
}
