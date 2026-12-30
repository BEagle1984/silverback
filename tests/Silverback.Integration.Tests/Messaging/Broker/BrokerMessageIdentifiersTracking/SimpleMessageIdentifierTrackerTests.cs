// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.BrokerMessageIdentifiersTracking;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.Broker.BrokerMessageIdentifiersTracking;

public class SimpleMessageIdentifierTrackerTests
{
    [Fact]
    public void GetCommitIdentifiers_ShouldReturnAllIdentifiers()
    {
        SimpleMessageIdentifiersTracker tracker = new();

        tracker.TrackIdentifier(new TestOffset("1", "1"));
        tracker.TrackIdentifier(new TestOffset("2", "2"));

        tracker.GetCommitIdentifiers().ShouldBe(
        [
            new TestOffset("1", "1"),
            new TestOffset("2", "2")
        ]);
    }

    [Fact]
    public void GetRollbackIdentifiers_ShouldReturnAllIdentifiers()
    {
        SimpleMessageIdentifiersTracker tracker = new();

        tracker.TrackIdentifier(new TestOffset("1", "1"));
        tracker.TrackIdentifier(new TestOffset("2", "2"));

        tracker.GetRollbackIdentifiers().ShouldBe(
        [
            new TestOffset("1", "1"),
            new TestOffset("2", "2")
        ]);
    }

    // A sequence can be rolled back while the messages are added to another one
    [Fact]
    public void GetIdentifiers_ShouldReturnSnapshot()
    {
        SimpleMessageIdentifiersTracker tracker = new();
        tracker.TrackIdentifier(new TestOffset("1", "1"));

        IReadOnlyCollection<IBrokerMessageIdentifier> commitIdentifiers = tracker.GetCommitIdentifiers();
        IReadOnlyCollection<IBrokerMessageIdentifier> rollbackIdentifiers = tracker.GetRollbackIdentifiers();
        tracker.TrackIdentifier(new TestOffset("2", "2"));

        commitIdentifiers.ShouldBe([new TestOffset("1", "1")]);
        rollbackIdentifiers.ShouldBe([new TestOffset("1", "1")]);
    }

    [Fact]
    public async Task GetIdentifiers_ShouldNotFail_WhenIdentifiersAreTrackedMeanwhile()
    {
        const int count = 20_000;
        SimpleMessageIdentifiersTracker tracker = new();

        Task tracking = Task.Run(() =>
        {
            for (int i = 0; i < count; i++)
            {
                tracker.TrackIdentifier(new TestOffset("1", $"{i}"));
            }
        });

        while (!tracking.IsCompleted)
        {
            // Enumerated, as the consumer does to commit and to roll back
            tracker.GetCommitIdentifiers().Cast<TestOffset>().ToList().Count.ShouldBeLessThanOrEqualTo(count);
            tracker.GetRollbackIdentifiers().Cast<TestOffset>().ToList().Count.ShouldBeLessThanOrEqualTo(count);
        }

        await tracking;
        tracker.GetCommitIdentifiers().Count.ShouldBe(count);
    }

    [Fact]
    public void TrackIdentifier_ShouldAddIdentifierDiscardingDuplicates()
    {
        SimpleMessageIdentifiersTracker tracker = new();

        tracker.TrackIdentifier(new TestOffset("1", "1"));
        tracker.TrackIdentifier(new TestOffset("2", "2"));
        tracker.TrackIdentifier(new TestOffset("1", "1"));

        tracker.GetCommitIdentifiers().ShouldBe(
        [
            new TestOffset("1", "1"),
            new TestOffset("2", "2")
        ]);
    }
}
