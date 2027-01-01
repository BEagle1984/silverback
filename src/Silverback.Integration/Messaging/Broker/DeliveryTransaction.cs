// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;

namespace Silverback.Messaging.Broker;

/// <summary>
///     The deliveries that share an outcome: a single message, the chunks of a message or the messages of a sequence.
/// </summary>
/// <remarks>
///     Guarded by the gate of the <see cref="DeliveryLedger" />, which is the only one to change it.
/// </remarks>
internal sealed class DeliveryTransaction
{
    /// <summary>
    ///     Gets or sets the outcome, or <c>null</c> if the transaction is still open.
    /// </summary>
    public DeliveryOutcome? Outcome { get; set; }

    /// <summary>
    ///     Gets a value indicating whether the outcome resolves the deliveries, and is therefore final.
    /// </summary>
    public bool IsCompleted => Outcome is DeliveryOutcome.Committed or DeliveryOutcome.Skipped;

    /// <summary>
    ///     Gets or sets a value indicating whether the outcome was refused, because the messages are read again anyway.
    /// </summary>
    public bool IsRefused { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether other messages are expected to join the transaction (e.g. the missing chunks of a
    ///     message), before its messages can be processed to the end.
    /// </summary>
    public bool IsWaitingForInput { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether <see cref="IsWaitingForInput" /> can't be set anymore, because the last message was
    ///     received or no other one is accepted.
    /// </summary>
    public bool IsInputClosed { get; set; }

    /// <summary>
    ///     Gets the deliveries that joined the transaction, possibly including some that were resolved on their own.
    /// </summary>
    public List<Delivery> Deliveries { get; } = [];
}
