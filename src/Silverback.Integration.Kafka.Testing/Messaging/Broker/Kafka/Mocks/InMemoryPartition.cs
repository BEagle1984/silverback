// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using Confluent.Kafka;
using Silverback.Messaging.Messages;

namespace Silverback.Messaging.Broker.Kafka.Mocks;

internal sealed class InMemoryPartition : IInMemoryPartition
{
    private readonly List<StoredMessage> _messages = [];

    private readonly System.Threading.Lock _syncLock = new();

    private readonly List<Transaction> _transactions = [];

    private Offset _nextOffset = new(0);

    public InMemoryPartition(in int index, InMemoryTopic topic)
    {
        Partition = new Partition(index);
        Topic = topic;
    }

    private enum StoredMessageStatus
    {
        Pending,

        Committed,

        Deleted
    }

    public Partition Partition { get; }

    public InMemoryTopic Topic { get; }

    public Offset FirstOffset { get; } = new(0);

    public Offset LastOffset { get; private set; } = Offset.Unset;

    public int TotalMessagesCount { get; private set; }

    public Offset Add(Message<byte[]?, byte[]?> message, Guid transactionalUniqueId)
    {
        lock (_syncLock)
        {
            SetTimestamp(message);
            Offset offset = _nextOffset++;

            // Like librdkafka, store a copy of the value, since the producer may hand over a buffer that it still references
            message = new Message<byte[]?, byte[]?>
            {
                Key = message.Key,
                Value = message.Value?.ToArray(),
                Headers = message.Headers,
                Timestamp = message.Timestamp
            };

            if (transactionalUniqueId == Guid.Empty)
            {
                _messages.Add(new StoredMessage(message, offset, StoredMessageStatus.Committed));
                TotalMessagesCount++;
                LastOffset = offset;
            }
            else
            {
                Transaction? transaction = _transactions.FirstOrDefault(transaction => transaction.Id == transactionalUniqueId);

                if (transaction == null)
                {
                    transaction = new Transaction(transactionalUniqueId);
                    _transactions.Add(transaction);
                }

                StoredMessage storedMessage = new(message, offset, StoredMessageStatus.Pending);
                _messages.Add(storedMessage);
                transaction.Messages.Add(storedMessage);
            }

            return offset;
        }
    }

    public bool TryPull(Offset offset, [NotNullWhen(true)] out ConsumeResult<byte[]?, byte[]?>? result)
    {
        lock (_syncLock)
        {
            while (offset.Value <= LastOffset && _messages.Count != 0)
            {
                StoredMessage storedMessage = _messages[(int)(offset.Value - FirstOffset.Value)];

                switch (storedMessage.Status)
                {
                    case StoredMessageStatus.Pending:
                        result = null;
                        return false;
                    case StoredMessageStatus.Deleted:
                        offset++;
                        continue;
                    default: // StoredMessageStatus.Committed
                        result = new ConsumeResult<byte[]?, byte[]?>
                        {
                            IsPartitionEOF = false,
                            Message = storedMessage.Message,
                            Offset = offset,
                            Partition = Partition,
                            Topic = Topic.Name
                        };
                        return true;
                }
            }
        }

        result = null;
        return false;
    }

    // Like the real Kafka, the offset of the first record of the oldest pending transaction, or the end of the log if none is pending
    public Offset GetLastStableOffset()
    {
        lock (_syncLock)
        {
            return _transactions.Count == 0
                ? _nextOffset
                : new Offset(_transactions.Min(transaction => transaction.Messages[0].Offset.Value));
        }
    }

    public IReadOnlyCollection<Message<byte[]?, byte[]?>> GetAllMessages()
    {
        lock (_syncLock)
        {
            return
            [
                .. _messages
                    .Where(message => message.Status == StoredMessageStatus.Committed)
                    .Select(message => message.Message)
            ];
        }
    }

    public void CommitTransaction(Guid transactionUniqueId)
    {
        lock (_syncLock)
        {
            Transaction? transaction = _transactions.FirstOrDefault(transaction => transaction.Id == transactionUniqueId);

            if (transaction == null)
                return;

            foreach (StoredMessage message in transaction.Messages)
            {
                message.Status = StoredMessageStatus.Committed;
            }

            _transactions.Remove(transaction);
            TotalMessagesCount += transaction.Messages.Count;
            LastOffset = Math.Max(LastOffset.Value, transaction.Messages.Max(message => message.Offset.Value));
        }
    }

    public void AbortTransaction(Guid transactionUniqueId)
    {
        lock (_syncLock)
        {
            Transaction? transaction = _transactions.FirstOrDefault(transaction => transaction.Id == transactionUniqueId);

            if (transaction == null)
                return;

            foreach (StoredMessage message in transaction.Messages)
            {
                message.Status = StoredMessageStatus.Deleted;
            }

            _transactions.Remove(transaction);
        }
    }

    private void SetTimestamp(Message<byte[]?, byte[]?> message)
    {
        IHeader? timestampHeader = message.Headers?.FirstOrDefault(header => header.Key == KafkaMessageHeaders.Timestamp);

        if (timestampHeader != null)
            message.Timestamp = new Timestamp(DateTime.Parse(Encoding.UTF8.GetString(timestampHeader.GetValueBytes()), CultureInfo.InvariantCulture));
        else if (message.Timestamp == Timestamp.Default)
            message.Timestamp = new Timestamp(Topic.TimeProvider.GetUtcNow().UtcDateTime);
    }

    private sealed class StoredMessage
    {
        public StoredMessage(Message<byte[]?, byte[]?> message, Offset offset, StoredMessageStatus status)
        {
            Message = message;
            Offset = offset;
            Status = status;
        }

        public Message<byte[]?, byte[]?> Message { get; }

        public Offset Offset { get; }

        public StoredMessageStatus Status { get; set; }
    }

    private sealed class Transaction
    {
        public Transaction(Guid id)
        {
            Id = id;
        }

        public Guid Id { get; }

        public List<StoredMessage> Messages { get; } = [];
    }
}
