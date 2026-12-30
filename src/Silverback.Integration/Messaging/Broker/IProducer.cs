// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Messaging.Validation;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Produces the messages to an endpoint.
/// </summary>
/// <remarks>
///     This is the component the <see cref="IPublisher" /> uses to write to the message broker. Use the <see cref="IPublisher" /> to publish
///     messages from the application code: it routes each message to the endpoints configured for its type and applies their settings. Producing
///     directly bypasses the outbox (<c>StoreToOutbox</c>) and the in-process subscribers (<c>EnableSubscribing</c>). To produce many messages
///     efficiently, use <c>WrapAndPublishBatchAsync</c> on the <see cref="IPublisher" /> or <see cref="IIntegrationPublisher" />.
/// </remarks>
public interface IProducer
{
    /// <summary>
    ///     Gets the producer name.
    /// </summary>
    string Name { get; }

    /// <summary>
    ///     Gets the name to be displayed in the human-targeted output (e.g. logs, health checks result, etc.).
    /// </summary>
    string DisplayName { get; }

    /// <summary>
    ///     Gets the endpoint configuration.
    /// </summary>
    ProducerEndpointConfiguration EndpointConfiguration { get; }

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <returns>
    ///     The <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    IBrokerMessageIdentifier? Produce(object? message, IReadOnlyCollection<MessageHeader>? headers = null);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope containing the message to be produced.
    /// </param>
    /// <returns>
    ///     The <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    IBrokerMessageIdentifier? Produce(IOutboundEnvelope envelope);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    void Produce(
        object? message,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <typeparam name="TState">
    ///     The type of the state object to be passed to the callbacks.
    /// </typeparam>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <param name="state">
    ///     The state object to be passed to the callbacks.
    /// </param>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    void Produce<TState>(
        object? message,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?, TState> onSuccess,
        Action<Exception, TState> onError,
        TState state);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <param name="envelope">
    ///     The envelope containing the message to be produced.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    void Produce(
        IOutboundEnvelope envelope,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <typeparam name="TState">
    ///     The type of the state object to be passed to the callbacks.
    /// </typeparam>
    /// <param name="envelope">
    ///     The envelope containing the message to be produced.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <param name="state">
    ///     The state object to be passed to the callbacks.
    /// </param>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    void Produce<TState>(
        IOutboundEnvelope envelope,
        Action<IBrokerMessageIdentifier?, TState> onSuccess,
        Action<Exception, TState> onError,
        TState state);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <param name="messageContent">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <returns>
    ///     The <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    IBrokerMessageIdentifier? RawProduce(
        byte[]? messageContent,
        IReadOnlyCollection<MessageHeader>? headers = null);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <param name="messageStream">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <returns>
    ///     The <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    IBrokerMessageIdentifier? RawProduce(
        Stream? messageStream,
        IReadOnlyCollection<MessageHeader>? headers = null);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <param name="messageContent">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    void RawProduce(
        byte[]? messageContent,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <typeparam name="TState">
    ///     The type of the state object to be passed to the callbacks.
    /// </typeparam>
    /// <param name="messageContent">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <param name="state">
    ///     The state object to be passed to the callbacks.
    /// </param>
    void RawProduce<TState>(
        byte[]? messageContent,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?, TState> onSuccess,
        Action<Exception, TState> onError,
        TState state);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <param name="messageStream">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    void RawProduce(
        Stream? messageStream,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?> onSuccess,
        Action<Exception> onError);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <remarks>
    ///     In this implementation the message is synchronously enqueued but produced asynchronously. The callbacks
    ///     are called when the message is actually produced (or the produce failed).
    /// </remarks>
    /// <typeparam name="TState">
    ///     The type of the state object to be passed to the callbacks.
    /// </typeparam>
    /// <param name="messageStream">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="onSuccess">
    ///     The callback to be invoked when the message is successfully produced.
    /// </param>
    /// <param name="onError">
    ///     The callback to be invoked when the produce fails.
    /// </param>
    /// <param name="state">
    ///     The state object to be passed to the callbacks.
    /// </param>
    void RawProduce<TState>(
        Stream? messageStream,
        IReadOnlyCollection<MessageHeader>? headers,
        Action<IBrokerMessageIdentifier?, TState> onSuccess,
        Action<Exception, TState> onError,
        TState state);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The ValueTask result contains the
    ///     <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    ValueTask<IBrokerMessageIdentifier?> ProduceAsync(
        object? message,
        IReadOnlyCollection<MessageHeader>? headers = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Produces the specified message.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope containing the message to be produced.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The ValueTask result contains the
    ///     <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    /// <exception cref="MessageValidationException">
    ///     The message is not valid and the <see cref="EndpointConfiguration.MessageValidationMode" /> is
    ///     <see cref="MessageValidationMode.ThrowException" />.
    /// </exception>
    ValueTask<IBrokerMessageIdentifier?> ProduceAsync(IOutboundEnvelope envelope, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <param name="messageContent">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The ValueTask result contains the
    ///     <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    ValueTask<IBrokerMessageIdentifier?> RawProduceAsync(
        byte[]? messageContent,
        IReadOnlyCollection<MessageHeader>? headers = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Produces the specified message as-is, without sending it through the behaviors pipeline.
    /// </summary>
    /// <param name="messageStream">
    ///     The message.
    /// </param>
    /// <param name="headers">
    ///     The optional message headers.
    /// </param>
    /// <param name="cancellationToken">
    ///     The cancellation token that can be used to cancel the operation.
    /// </param>
    /// <returns>
    ///     A <see cref="ValueTask{TResult}" /> representing the asynchronous operation. The ValueTask result contains the
    ///     <see cref="IBrokerMessageIdentifier" /> of the produced record.
    /// </returns>
    /// <exception cref="ProduceException">
    ///     The message couldn't be produced.
    /// </exception>
    ValueTask<IBrokerMessageIdentifier?> RawProduceAsync(
        Stream? messageStream,
        IReadOnlyCollection<MessageHeader>? headers = null,
        CancellationToken cancellationToken = default);
}
