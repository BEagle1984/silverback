// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

internal sealed class ConsumerStatusInfo : IConsumerStatusInfo
{
    private const int MaxHistorySize = 10;

    private readonly TimeProvider _timeProvider;

    private readonly System.Threading.Lock _syncLock = new();

    // Never modified in place: the getter hands out this instance
    private IReadOnlyCollection<IConsumerStatusChange> _history = [];

    public ConsumerStatusInfo(TimeProvider timeProvider)
    {
        _timeProvider = Check.NotNull(timeProvider);
    }

    // Locked, though only a reference is read: a caller that has seen the new Status must also see its change in the history
    public IReadOnlyCollection<IConsumerStatusChange> History
    {
        get
        {
            lock (_syncLock)
            {
                return _history;
            }
        }
    }

    public ConsumerStatus Status { get; private set; }

    public int ConsumedMessagesCount { get; private set; }

    public DateTime? LatestConsumedMessageTimestamp { get; private set; }

    public IBrokerMessageIdentifier? LatestConsumedMessageIdentifier { get; private set; }

    public void SetStopped()
    {
        lock (_syncLock)
        {
            if (Status > ConsumerStatus.Stopped)
                ChangeStatus(ConsumerStatus.Stopped);
        }
    }

    public void SetStarted()
    {
        lock (_syncLock)
        {
            if (Status < ConsumerStatus.Started)
                ChangeStatus(ConsumerStatus.Started);
        }
    }

    public void RevertConnected()
    {
        lock (_syncLock)
        {
            // Checked inside the lock: a concurrent stop must not be reverted to Started
            if (Status > ConsumerStatus.Started)
                ChangeStatus(ConsumerStatus.Started);
        }
    }

    public void SetConnected()
    {
        lock (_syncLock)
        {
            ChangeStatus(ConsumerStatus.Connected);
        }
    }

    public void RecordConsumedMessage(IBrokerMessageIdentifier? brokerMessageIdentifier)
    {
        lock (_syncLock)
        {
            if (Status is ConsumerStatus.Started or ConsumerStatus.Connected)
                ChangeStatus(ConsumerStatus.Consuming);

            ConsumedMessagesCount++;
            LatestConsumedMessageTimestamp = _timeProvider.GetUtcNow().UtcDateTime;
            LatestConsumedMessageIdentifier = brokerMessageIdentifier;
        }
    }

    private void ChangeStatus(ConsumerStatus status)
    {
        Status = status;

        _history = [.. _history.TakeLast(MaxHistorySize - 1), new ConsumerStatusChange(status, _timeProvider.GetUtcNow().UtcDateTime)];
    }
}
