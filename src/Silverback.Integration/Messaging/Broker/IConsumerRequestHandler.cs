// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Threading;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Handles the requests to stop or reconnect the consumer that come from the processing of the consumed messages. A request is carried
///     out later, since the stop waits for the processing, which must therefore never wait for it.
/// </summary>
internal interface IConsumerRequestHandler
{
    /// <summary>
    ///     Gets the token that is canceled as soon as the processing requests a stop or a reconnection, or when the consumer stops for any
    ///     other reason, and replaced when it's started again. The token held by the processing tells whether its requests are outdated. The
    ///     subscribers are notified with another token, canceled only once the reading is stopped.
    /// </summary>
    CancellationToken ProcessingToken { get; }

    /// <summary>
    ///     Requests the consumer to stop and its client to disconnect. The request is ignored if it's outdated, because the consumer was
    ///     stopped (and possibly started again) in the meantime: by the user or the host, or by a lost connection or a reconnection, which
    ///     consumes the message again. Otherwise the token is canceled before returning: no channel must process or commit any further message.
    /// </summary>
    /// <param name="brokerMessageIdentifier">
    ///     The identifier of the message whose processing requests the stop, or <c>null</c> if the request isn't related to a message. The
    ///     request is ignored if the message doesn't belong to the current processing anymore (e.g. its Kafka partition was revoked).
    /// </param>
    /// <param name="processingToken">
    ///     The <see cref="ProcessingToken" /> retrieved when the requesting processing started.
    /// </param>
    void RequestStop(IBrokerMessageIdentifier? brokerMessageIdentifier, CancellationToken processingToken);

    /// <summary>
    ///     Requests the client to reconnect. The request is ignored if it's outdated and otherwise cancels the token, as for
    ///     <see cref="RequestStop" />.
    /// </summary>
    /// <param name="processingToken">
    ///     The <see cref="ProcessingToken" /> retrieved when the requesting processing started.
    /// </param>
    void RequestReconnect(CancellationToken processingToken);

    /// <summary>
    ///     Cancels the <see cref="ProcessingToken" /> right away, for no channel to process any further message while the consumer is being
    ///     stopped by its own processing. The token isn't canceled if it's outdated, so as not to interrupt the processing started since
    ///     then. The caller must then stop the consumer.
    /// </summary>
    /// <param name="processingToken">
    ///     The <see cref="ProcessingToken" /> retrieved when the calling processing started.
    /// </param>
    void CancelProcessing(CancellationToken processingToken);
}
