// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker;

/// <summary>
///     A <see cref="BrokerMessage" /> read by a channel incarnation. A message that is read again is a new delivery.
/// </summary>
/// <remarks>
///     Changed only by the <see cref="DeliveryLedger" />, while holding its gate.
/// </remarks>
internal sealed class Delivery
{
    public Delivery(BrokerMessage message)
    {
        Message = message;
    }

    public BrokerMessage Message { get; }

    /// <summary>
    ///     Gets or sets the transaction that decides the outcome of the delivery, or <c>null</c> if it didn't join any yet.
    /// </summary>
    public DeliveryTransaction? Transaction { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the delivery was committed or skipped. It's never reset.
    /// </summary>
    public bool IsResolved { get; set; }
}
