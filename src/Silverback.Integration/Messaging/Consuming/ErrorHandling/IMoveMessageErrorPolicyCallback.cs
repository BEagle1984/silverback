// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Consuming.ErrorHandling;

/// <summary>
///     Declares the <see cref="OnMovingMessageAsync" /> callback.
/// </summary>
public interface IMoveMessageErrorPolicyCallback : IErrorPolicyCallback
{
    /// <summary>
    ///     Called when the <see cref="MoveMessageErrorPolicy" /> is about to be applied, before the message is produced to
    ///     the target endpoint.
    /// </summary>
    /// <param name="envelope">
    ///     The envelope containing the message that couldn't be processed. Check <see cref="IInboundEnvelope.IsDeserialized" />
    ///     before using the <see cref="IEnvelope.Message" />, since the error could have occurred before or during the deserialization.
    /// </param>
    /// <param name="exception">
    ///     The exception that caused the policy to be applied.
    /// </param>
    /// <returns>
    ///     A <see cref="Task" /> representing the asynchronous operation.
    /// </returns>
    Task OnMovingMessageAsync(IInboundEnvelope envelope, Exception exception);
}
