// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;

namespace Silverback.Messaging.Broker;

/// <summary>
///     The deliveries of a <see cref="ChannelIncarnation" /> that aren't resolved yet, in receive order.
/// </summary>
/// <remarks>
///     It only observes the outcomes decided by the consumer. Kafka relies on it to never commit past an unresolved message. The unknown
///     identifiers are ignored, such as the ones of the deliveries already resolved.
/// </remarks>
internal sealed class DeliveryLedger
{
    private readonly Action<IReadOnlyCollection<BrokerMessage>>? _onResolved;

    // Nothing is called while holding it
    private readonly System.Threading.Lock _gate = new();

    private readonly LinkedList<Delivery> _unresolved = [];

    private readonly Dictionary<IBrokerMessageIdentifier, LinkedListNode<Delivery>> _nodes = [];

    private bool _hasUnexplained;

    /// <summary>
    ///     Initializes a new instance of the <see cref="DeliveryLedger" /> class.
    /// </summary>
    /// <param name="onResolved">
    ///     The function to be called with the messages that aren't tracked anymore, on the thread that reports their outcome: the ones that
    ///     were resolved, and the ones removed by <see cref="LeaveUnexplained" />.
    /// </param>
    public DeliveryLedger(Action<IReadOnlyCollection<BrokerMessage>>? onResolved = null)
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
            if (_nodes.TryGetValue(message.Identifier, out LinkedListNode<Delivery>? unresolvedNode))
                return unresolvedNode.Value;

            LinkedListNode<Delivery> node = _unresolved.AddLast(new Delivery(message));
            _nodes.Add(message.Identifier, node);

            return node.Value;
        }
    }

    /// <summary>
    ///     Lets the transaction decide the outcome of a delivery. If the delivery belongs to another transaction already (e.g. the one of a
    ///     chunked message that is added to a batch), all the deliveries of that transaction are moved.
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
            if (!_nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node))
                return false;

            JoinCore(node.Value, transaction);
            ResolveIfCompletedCore(transaction, resolvedMessages);
        }

        NotifyResolved(resolvedMessages);

        return resolvedMessages.Count > 0;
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
    public void Report(DeliveryTransaction transaction, IBrokerMessageIdentifier identifier, DeliveryOutcome outcome)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            if (transaction.IsCompleted)
                return;

            if (_nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node) && node.Value.Transaction == null)
                JoinCore(node.Value, transaction);

            transaction.Outcome = outcome;
            ResolveIfCompletedCore(transaction, resolvedMessages);
        }

        NotifyResolved(resolvedMessages);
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
                if (_nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node))
                    ResolveCore(node.Value, resolvedMessages);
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
    ///     <c>true</c> if the message was dropped, otherwise <c>false</c>.
    /// </returns>
    public bool TryDrop(IBrokerMessageIdentifier identifier)
    {
        List<BrokerMessage> resolvedMessages = [];

        lock (_gate)
        {
            if (!_nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node) || node.Value.Transaction != null)
                return false;

            ResolveCore(node.Value, resolvedMessages);
        }

        NotifyResolved(resolvedMessages);

        return true;
    }

    /// <summary>
    ///     Reports a message that leaves the consumer without a transaction, for an unknown reason. It's ignored if the message belongs to a
    ///     transaction or was resolved already.
    /// </summary>
    /// <remarks>
    ///     Only the first one stays unresolved, which is enough for the checks to fail. The next ones are removed, since there can be any
    ///     number of them (e.g. if a custom behavior drops the messages).
    /// </remarks>
    /// <param name="identifier">
    ///     The identifier of the message.
    /// </param>
    public void LeaveUnexplained(IBrokerMessageIdentifier identifier)
    {
        List<BrokerMessage> removedMessages = [];

        lock (_gate)
        {
            if (!_nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node) || node.Value.Transaction != null)
                return;

            if (_hasUnexplained)
                RemoveCore(node.Value, removedMessages);

            _hasUnexplained = true;
        }

        NotifyResolved(removedMessages);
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

            if (identifier != null && _nodes.TryGetValue(identifier, out LinkedListNode<Delivery>? node) && node.Value.Transaction == null)
                identifiers.Add(identifier);

            return identifiers;
        }
    }

    /// <summary>
    ///     Gets the deliveries that aren't resolved yet, in receive order.
    /// </summary>
    /// <returns>
    ///     The deliveries.
    /// </returns>
    public IReadOnlyList<Delivery> GetUnresolved()
    {
        lock (_gate)
        {
            return [.. _unresolved];
        }
    }

    /// <summary>
    ///     Gets the messages whose delivery neither has an outcome nor belongs to a transaction, in receive order.
    /// </summary>
    /// <returns>
    ///     The messages.
    /// </returns>
    public IReadOnlyList<BrokerMessage> GetUnexplained()
    {
        lock (_gate)
        {
            return [.. _unresolved.Where(delivery => delivery.Transaction == null).Select(delivery => delivery.Message)];
        }
    }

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
        RemoveCore(delivery, resolvedMessages);
        delivery.IsResolved = true;
    }

    private void RemoveCore(Delivery delivery, List<BrokerMessage> removedMessages)
    {
        // Already resolved on its own, and possibly received again since
        if (!_nodes.TryGetValue(delivery.Message.Identifier, out LinkedListNode<Delivery>? node) || node.Value != delivery)
            return;

        _nodes.Remove(delivery.Message.Identifier);
        _unresolved.Remove(node);
        removedMessages.Add(delivery.Message);
    }

    private void NotifyResolved(List<BrokerMessage> resolvedMessages)
    {
        if (resolvedMessages.Count > 0)
            _onResolved?.Invoke(resolvedMessages);
    }
}
