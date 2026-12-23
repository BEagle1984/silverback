// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Producing.Enrichers;
using Silverback.Messaging.Producing.Routing;
using Silverback.Messaging.Sequences.Chunking;
using Silverback.Util;

namespace Silverback.Messaging.Consuming.ErrorHandling;

/// <summary>
///     This policy moves the message that failed to be processed to the configured endpoint.
/// </summary>
/// <remarks>
///     This policy can be used also to move the message at the end of the current topic to retry it later on.
///     The number of retries can be limited using <see cref="ErrorPolicyBase.MaxFailedAttempts" />.
///     A chunked message that is processed once all its chunks are received (always with MQTT, depending on the configuration with Kafka)
///     is moved as a single message, chunked again according to the settings of the target endpoint. The ones processed while their chunks
///     are received and the batches can't be moved.
/// </remarks>
public record MoveMessageErrorPolicy : ErrorPolicyBase
{
    /// <summary>
    ///     Initializes a new instance of the <see cref="MoveMessageErrorPolicy" /> class.
    /// </summary>
    /// <param name="endpointName">
    ///     The endpoint name. It could be either the topic/queue name or the friendly name of an endpoint that is already configured with
    ///     a producer.
    /// </param>
    internal MoveMessageErrorPolicy(string endpointName)
    {
        EndpointName = Check.NotNull(endpointName);
    }

    /// <summary>
    ///     Gets the destination endpoint name. It could be either the topic/queue name or the friendly name of an endpoint that is already
    ///     configured with a producer.
    /// </summary>
    public string EndpointName { get; }

    /// <summary>
    ///     Gets an <see cref="Action{T1,T2}" /> to be used to modify the message before moving it to the destination endpoint.
    /// </summary>
    public Action<IOutboundEnvelope, Exception>? TransformMessageAction { get; init; }

    /// <inheritdoc cref="ErrorPolicyBase.BuildCore" />
    protected override ErrorPolicyImplementation BuildCore(IServiceProvider serviceProvider) =>
        new MoveMessageErrorPolicyImplementation(
            EndpointName,
            serviceProvider.GetRequiredService<IProducerCollection>(),
            TransformMessageAction,
            MaxFailedAttempts,
            ExcludedExceptions,
            IncludedExceptions,
            ApplyRule,
            MessageToPublishFactory,
            serviceProvider.GetRequiredService<IBrokerOutboundMessageEnrichersFactory>(),
            serviceProvider,
            serviceProvider.GetRequiredService<ISilverbackLogger<MoveMessageErrorPolicy>>());

    private sealed class MoveMessageErrorPolicyImplementation : ErrorPolicyImplementation
    {
        private readonly string _endpointName;

        private readonly IProducerCollection _producers;

        private readonly Action<IOutboundEnvelope, Exception>? _transformationAction;

        private readonly ISilverbackLogger<MoveMessageErrorPolicy> _logger;

        private readonly IBrokerOutboundMessageEnrichersFactory _enricherFactory;

        private IProducer? _producer;

        public MoveMessageErrorPolicyImplementation(
            string endpointName,
            IProducerCollection producers,
            Action<IOutboundEnvelope, Exception>? transformationAction,
            int? maxFailedAttempts,
            IReadOnlyCollection<Type> excludedExceptions,
            IReadOnlyCollection<Type> includedExceptions,
            Func<IInboundEnvelope, Exception, bool>? applyRule,
            Func<IInboundEnvelope, Exception, object?>? messageToPublishFactory,
            IBrokerOutboundMessageEnrichersFactory enricherFactory,
            IServiceProvider serviceProvider,
            ISilverbackLogger<MoveMessageErrorPolicy> logger)
            : base(
                maxFailedAttempts,
                excludedExceptions,
                includedExceptions,
                applyRule,
                messageToPublishFactory,
                serviceProvider,
                logger)
        {
            _endpointName = endpointName;
            _producers = producers;
            _transformationAction = transformationAction;
            _enricherFactory = enricherFactory;
            _logger = logger;
        }

        public override bool CanHandle(ConsumerPipelineContext context, Exception exception)
        {
            Check.NotNull(context);

            if (context.Sequence != null)
            {
                _logger.LogCannotMoveSequence(context.Envelope, context.Sequence);
                return false;
            }

            return base.CanHandle(context, exception);
        }

        internal override ValueTask InvokePolicyCallbacksAsync(
            ErrorPolicyCallbacksInvoker callbacksInvoker,
            IInboundEnvelope envelope,
            Exception exception) =>
            callbacksInvoker.InvokeAsync<IMoveMessageErrorPolicyCallback>(callback => callback.OnMovingMessageAsync(envelope, exception));

        protected override async Task<bool> ApplyPolicyAsync(ConsumerPipelineContext context, Exception exception)
        {
            Check.NotNull(context);
            Check.NotNull(exception);

            await PublishToNewEndpointAsync(context, exception).ConfigureAwait(false);

            await context.TransactionManager.RollbackAsync(exception, true).ConfigureAwait(false);

            return true;
        }

        private static void RewindIfSeekable(Stream? stream)
        {
            if (stream is { CanSeek: true })
                stream.Position = 0;
        }

        private async ValueTask PublishToNewEndpointAsync(ConsumerPipelineContext context, Exception exception)
        {
            IInboundEnvelope envelope = context.Envelope;

            _producer ??= _producers.GetProducerForEndpoint(_endpointName);

            // Move the message as it was received, even if its stream was read by the deserializer or by the subscriber
            RewindIfSeekable(envelope.RawMessage);

            if (envelope.Message is IBinaryMessage binaryMessage)
                RewindIfSeekable(binaryMessage.Content);

            // A message deserialized to null must be moved as null, even if its payload wasn't (e.g. it was empty)
            IOutboundEnvelope outboundEnvelope = OutboundEnvelopeFactory.CreateEnvelope(
                envelope.IsDeserialized ? envelope.Message : envelope.RawMessage,
                envelope.Headers,
                _producer.EndpointConfiguration,
                _producer);

            // The target endpoint chunks the message again according to its own settings, unless it's moving a single chunk of the message
            if (context.ChunkedMessage != null || ChunkHeaders.Read(outboundEnvelope.Headers) is { Index: not null, IsPartOfMessage: false })
                ChunkHeaders.Remove(outboundEnvelope.Headers);

            IMovePolicyMessageEnricher enricher = _enricherFactory.GetMovePolicyEnricher(envelope.Endpoint);
            enricher.Enrich(envelope, outboundEnvelope, exception);

            _transformationAction?.Invoke(outboundEnvelope, exception);

            await _producer.ProduceAsync(outboundEnvelope).ConfigureAwait(false);

            _logger.LogMessageMoved(envelope, _producer.EndpointConfiguration);
        }
    }
}
