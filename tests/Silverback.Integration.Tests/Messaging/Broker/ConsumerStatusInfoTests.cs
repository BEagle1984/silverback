// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Silverback.Messaging.Broker;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker;

public class ConsumerStatusInfoTests
{
    [Fact]
    public void History_ShouldBeRolledOver()
    {
        ConsumerStatusInfo statusInfo = new(TimeProvider.System);

        for (int i = 0; i < 5; i++)
        {
            statusInfo.SetStarted();
            statusInfo.SetStopped();
        }

        statusInfo.History.Count.ShouldBe(10);
        statusInfo.History.First().Status.ShouldBe(ConsumerStatus.Started);

        statusInfo.SetConnected();

        statusInfo.History.Count.ShouldBe(10);
        statusInfo.History.First().Status.ShouldBe(ConsumerStatus.Stopped);
    }

    [Fact]
    public void History_ShouldReturnSnapshot()
    {
        ConsumerStatusInfo statusInfo = new(TimeProvider.System);
        statusInfo.SetStarted();

        IReadOnlyCollection<IConsumerStatusChange> history = statusInfo.History;
        statusInfo.SetConnected();

        history.Select(change => change.Status).ShouldBe([ConsumerStatus.Started]);
        statusInfo.History.Select(change => change.Status).ShouldBe([ConsumerStatus.Started, ConsumerStatus.Connected]);
    }

    [Theory]
    [InlineData(ConsumerStatus.Connected)]
    [InlineData(ConsumerStatus.Consuming)]
    public void RevertConnected_ShouldSetStarted_WhenConnected(ConsumerStatus status)
    {
        ConsumerStatusInfo statusInfo = new(TimeProvider.System);
        statusInfo.SetStarted();
        statusInfo.SetConnected();

        if (status == ConsumerStatus.Consuming)
            statusInfo.RecordConsumedMessage(null);

        statusInfo.RevertConnected();

        statusInfo.Status.ShouldBe(ConsumerStatus.Started);
    }

    [Fact]
    public void RevertConnected_ShouldNotChangeStatus_WhenStopped()
    {
        ConsumerStatusInfo statusInfo = new(TimeProvider.System);
        statusInfo.SetStarted();
        statusInfo.SetConnected();
        statusInfo.SetStopped();

        statusInfo.RevertConnected();

        statusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        statusInfo.History.Count.ShouldBe(3);
    }

    [Fact]
    public void RevertConnected_ShouldNotChangeStatus_WhenStarted()
    {
        ConsumerStatusInfo statusInfo = new(TimeProvider.System);
        statusInfo.SetStarted();

        statusInfo.RevertConnected();

        statusInfo.Status.ShouldBe(ConsumerStatus.Started);
        statusInfo.History.Count.ShouldBe(1);
    }

    [Fact]
    public void History_ShouldContainUtcTimestamps()
    {
        FakeTimeProvider timeProvider = new();
        ConsumerStatusInfo statusInfo = new(timeProvider);
        DateTime startTime = timeProvider.GetUtcNow().UtcDateTime;

        statusInfo.SetStarted();
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        statusInfo.SetConnected();

        statusInfo.History.Select(change => change.Timestamp).ShouldBe([startTime, startTime.AddMinutes(1)]);
        statusInfo.History.ShouldAllBe(change => change.Timestamp!.Value.Kind == DateTimeKind.Utc);
    }

    [Fact]
    public void RecordConsumedMessage_ShouldSetUtcTimestamp()
    {
        FakeTimeProvider timeProvider = new();
        timeProvider.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(5), "test", "test"));
        ConsumerStatusInfo statusInfo = new(timeProvider);

        statusInfo.RecordConsumedMessage(null);

        DateTime timestamp = statusInfo.LatestConsumedMessageTimestamp.ShouldNotBeNull();
        timestamp.ShouldBe(timeProvider.GetUtcNow().UtcDateTime);
        timestamp.Kind.ShouldBe(DateTimeKind.Utc);
    }
}
