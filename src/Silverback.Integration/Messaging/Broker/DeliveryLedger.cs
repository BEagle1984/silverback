// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;

namespace Silverback.Messaging.Broker;

/// <summary>
///     The deliveries of a <see cref="ChannelIncarnation" /> that aren't resolved yet.
/// </summary>
/// <remarks>
///     It only observes the outcomes decided by the consumer. Kafka relies on it to never commit past an unresolved message, and MQTT to
///     acknowledge only the resolved ones. The unknown identifiers are ignored, such as the ones of the deliveries already resolved.
/// </remarks>
internal sealed class DeliveryLedger
{
    private readonly Func<IReadOnlyCollection<BrokerMessage>, bool>? _onResolved;

    // Nothing is called while holding it
    private readonly System.Threading.Lock _gate = new();

    private readonly Dictionary<IBrokerMessageIdentifier, Delivery> _unresolved = [];

    /// <summary>
    ///     Initializes a new instance of the <see cref="DeliveryLedger" /> class.
    /// </summary>
    /// <param name="onResolved">
    ///     The function to be called with the messages that were resolved, on the thread that reports their outcome. It returns <c>false</c>
    ///     to refuse the outcome, because the messages are read again anyway (e.g. they follow a message that was rolled back).
    /// </param>
    public DeliveryLedger(Func<IReadOnlyCollection<BrokerMessage>, bool>? onResolved = null)
    {
        _onResolved = onResolved;
    }

    /// <summary>
    ///     Adds the delivery of a message that is about to be processed. It's ignored if the same message is still unresolved.
    /// </summary>
    /// <param name="message">
    ///     The message.
    /// </param>
    /// <returns>
    ///     The delivery, or the unresolved one of the same message.
    /// </returns>
    public Delivery Add(BrokerMessage message)
    {
        lock (_gate)
        {
            if (_unresolved.TryGetValue(message.Identifier, out Delivery? unresolvedDelivery))
                return unresolvedDelivery;

            Delivery delivery = new(message);
            _unresolved.Add(message.Identifier, delivery);

            return delivery;
        }
    }

    /// <summary>
    ///     Lets the transaction decide the outcome of a delivery. If the delivery belongs to another transaction already (e.g. the one of a
    ///     chunked message that is added to a batch), all the deliveries of that transaction are moved. The transaction isn't waiting for
    ///     other messages anymore, unless <see cref="ExpectInput" /> is called again, since the message could be the last one.
    /// </summary>
    /// <param name="identifier">
    ///     The identifier of the message.
    /// </param>
    /// <param name="transaction">
    ///     The transaction, which may have an outcome already.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the delivery was resolved, because the transaction is completed already, otherwise <c>false</c>.
    /// </returns>
    public bool Join(IBrokerMessageIdentifier identifier, DeliveryTransaction transaction)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            transaction.IsWaitingForInput = false;

            if (!_unresolved.TryGetValue(identifier, out Delivery? delivery))
                return false;

            JoinCore(delivery, transaction);
            ResolveIfCompletedCore(transaction, resolvedMessages);
        }

        NotifyResolved(resolvedMessages);

        return resolvedMessages.Count > 0;
    }

    /// <summary>
    ///     Reports that a transaction needs other messages to be completed (e.g. the missing chunks of a message). It's ignored if its input
    ///     was closed.
    /// </summary>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    public void ExpectInput(DeliveryTransaction transaction)
    {
        lock (_gate)
        {
            transaction.IsWaitingForInput = !transaction.IsInputClosed;
        }
    }

    /// <summary>
    ///     Reports that a transaction isn't waiting for other messages, for good.
    /// </summary>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    public void CloseInput(DeliveryTransaction transaction)
    {
        lock (_gate)
        {
            transaction.IsWaitingForInput = false;
            transaction.IsInputClosed = true;
        }
    }

    /// <summary>
    ///     Checks whether the specified messages are all waiting for other ones to be received (e.g. the chunks of an incomplete message).
    /// </summary>
    /// <param name="identifiers">
    ///     The identifiers of the messages.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the messages are all waiting, <c>false</c> if any of them is being processed, was rolled back or is resolved.
    /// </returns>
    public bool AreWaitingForInput(IEnumerable<IBrokerMessageIdentifier> identifiers)
    {
        lock (_gate)
        {
            return identifiers.All(identifier =>
                _unresolved.TryGetValue(identifier, out Delivery? delivery) && IsWaitingForInputCore(delivery));
        }
    }

    /// <summary>
    ///     Gets the messages that are waiting for other ones to be received (see <see cref="AreWaitingForInput" />), in no particular order.
    /// </summary>
    /// <returns>
    ///     The identifiers of the messages.
    /// </returns>
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetWaitingForInput()
    {
        lock (_gate)
        {
            return [.. _unresolved.Where(entry => IsWaitingForInputCore(entry.Value)).Select(entry => entry.Key)];
        }
    }

    /// <summary>
    ///     Reports the outcome of a transaction. It's ignored if the deliveries of the transaction were resolved already.
    /// </summary>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    /// <param name="identifier">
    ///     The identifier of the message that the transaction was created for, which joins it unless it belongs to another one.
    /// </param>
    /// <param name="outcome">
    ///     The outcome.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the outcome was accepted, or <c>false</c> if the messages are read again anyway. It's the same each time that a
    ///     resolved transaction is reported.
    /// </returns>
    public bool Report(DeliveryTransaction transaction, IBrokerMessageIdentifier identifier, DeliveryOutcome outcome)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            if (transaction.IsCompleted)
                return !transaction.IsRefused;

            if (_unresolved.TryGetValue(identifier, out Delivery? delivery) && delivery.Transaction == null)
                JoinCore(delivery, transaction);

            transaction.Outcome = outcome;
            ResolveIfCompletedCore(transaction, resolvedMessages);
        }

        if (NotifyResolved(resolvedMessages))
            return true;

        lock (_gate)
        {
            transaction.IsRefused = true;
        }

        return false;
    }

    /// <summary>
    ///     Reports the messages that were ignored by the sequence that they were added to (e.g. filtered or unhandled), without deciding the
    ///     outcome of their transaction, which can be the one of the sequence.
    /// </summary>
    /// <param name="identifiers">
    ///     The identifiers of the messages.
    /// </param>
    public void Skip(IEnumerable<IBrokerMessageIdentifier> identifiers)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            foreach (IBrokerMessageIdentifier identifier in identifiers)
            {
                if (_unresolved.TryGetValue(identifier, out Delivery? delivery))
                    ResolveCore(delivery, resolvedMessages);
            }
        }

        NotifyResolved(resolvedMessages);
    }

    /// <summary>
    ///     Reports a message that leaves the consumer without a transaction. It's ignored if the message belongs to a transaction, which
    ///     decides its outcome.
    /// </summary>
    /// <param name="identifier">
    ///     The identifier of the message.
    /// </param>
    /// <param name="outcome">
    ///     The outcome.
    /// </param>
    public void Leave(IBrokerMessageIdentifier identifier, DeliveryOutcome outcome) =>
        Report(new DeliveryTransaction(), identifier, outcome);

    /// <summary>
    ///     Reports a message whose pipeline returned as skipped, if it was dropped: it has neither an outcome nor a transaction, because a
    ///     behavior didn't pass it on.
    /// </summary>
    /// <param name="identifier">
    ///     The identifier of the message.
    /// </param>
    /// <returns>
    ///     <c>true</c> if the message was dropped, or <c>false</c> if it wasn't or if it's read again anyway.
    /// </returns>
    public bool TryDrop(IBrokerMessageIdentifier identifier)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            if (!_unresolved.TryGetValue(identifier, out Delivery? delivery) || delivery.Transaction != null)
                return false;

            ResolveCore(delivery, resolvedMessages);
        }

        return NotifyResolved(resolvedMessages);
    }

    /// <summary>
    ///     Gets the messages of a transaction that aren't resolved yet.
    /// </summary>
    /// <param name="transaction">
    ///     The transaction.
    /// </param>
    /// <param name="identifier">
    ///     The identifier of the message that the transaction was created for, which is included unless it belongs to another one, or
    ///     <c>null</c> to get only the messages that joined the transaction already.
    /// </param>
    /// <returns>
    ///     The identifiers of the messages.
    /// </returns>
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetUnresolved(DeliveryTransaction transaction, IBrokerMessageIdentifier? identifier)
    {
        lock (_gate)
        {
            List<IBrokerMessageIdentifier> identifiers =
            [
                .. transaction.Deliveries.Where(delivery => !delivery.IsResolved).Select(delivery => delivery.Message.Identifier)
            ];

            if (identifier != null && _unresolved.TryGetValue(identifier, out Delivery? ownDelivery) && ownDelivery.Transaction == null)
                identifiers.Add(identifier);

            return identifiers;
        }
    }

    /// <summary>
    ///     Gets all the messages that aren't resolved yet, in no particular order.
    /// </summary>
    /// <returns>
    ///     The identifiers of the messages.
    /// </returns>
    public IReadOnlyCollection<IBrokerMessageIdentifier> GetUnresolved()
    {
        lock (_gate)
        {
            return [.. _unresolved.Keys];
        }
    }

    private static bool IsWaitingForInputCore(Delivery delivery) => delivery.Transaction is { IsWaitingForInput: true, Outcome: null };

    private static void JoinCore(Delivery delivery, DeliveryTransaction transaction)
    {
        if (delivery.Transaction == transaction)
            return;

        if (delivery.Transaction is not { } previousTransaction)
        {
            delivery.Transaction = transaction;
            transaction.Deliveries.Add(delivery);
            return;
        }

        foreach (Delivery movedDelivery in previousTransaction.Deliveries)
        {
            movedDelivery.Transaction = transaction;
        }

        transaction.Deliveries.AddRange(previousTransaction.Deliveries);
        previousTransaction.Deliveries.Clear();
    }

    private void ResolveIfCompletedCore(DeliveryTransaction transaction, List<BrokerMessage> resolvedMessages)
    {
        if (!transaction.IsCompleted)
            return;

        foreach (Delivery delivery in transaction.Deliveries)
        {
            ResolveCore(delivery, resolvedMessages);
        }

        transaction.Deliveries.Clear();
    }

    private void ResolveCore(Delivery delivery, List<BrokerMessage> resolvedMessages)
    {
        delivery.IsResolved = true;

        // Already resolved on its own, and possibly received again since
        if (_unresolved.GetValueOrDefault(delivery.Message.Identifier) != delivery)
            return;

        _unresolved.Remove(delivery.Message.Identifier);
        resolvedMessages.Add(delivery.Message);
    }

    // Returns false if the outcome of the messages was refused
    private bool NotifyResolved(List<BrokerMessage> resolvedMessages) =>
        resolvedMessages.Count == 0 || _onResolved == null || _onResolved.Invoke(resolvedMessages);
}
