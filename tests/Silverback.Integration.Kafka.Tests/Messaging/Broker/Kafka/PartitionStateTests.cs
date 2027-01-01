// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionStateTests
{
    private static readonly TopicPartition Partition = new("topic", 0);

    private readonly PartitionState _partition = new(Partition);

    [Theory]
    [InlineData("", false, false)]
    [InlineData("assign", true, false)]
    [InlineData("assign,unassign", false, false)]
    [InlineData("assign statically", true, false)]
    [InlineData("assign,lose", false, false)]
    [InlineData("assign,revoke", false, true)]
    [InlineData("assign,revoke,lose", false, true)]
    [InlineData("assign,revoke,assign statically", true, false)]
    [InlineData("assign,revoke,unassign", false, true)]
    [InlineData("assign,revoke,assign", true, false)]
    [InlineData("revoke", false, true)]
    [InlineData("unassign", false, false)]
    public void Ownership_ShouldFollowAssignment(string steps, bool isAssigned, bool isRevoked)
    {
        foreach (string step in steps.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (step)
            {
                case "assign":
                    _partition.Assign(10);
                    break;
                case "assign statically":
                    _partition.AssignStatically(10);
                    break;
                case "unassign":
                    _partition.Unassign();
                    break;
                case "lose":
                    _partition.Lose();
                    break;
                default:
                    _partition.BeginRevocation();
                    _partition.EndRevocation();
                    break;
            }
        }

        _partition.IsAssigned.ShouldBe(isAssigned);
        _partition.IsRevoked.ShouldBe(isRevoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Assign_ShouldReplacePosition(bool isStatic)
    {
        PartitionPosition previousPosition = AssignAndSeek();

        if (isStatic)
            _partition.AssignStatically(3);
        else
            _partition.Assign(3);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker?.StartOffset.ShouldBe(new Offset(3));
        _partition.Position.IsUnknown.ShouldBe(isStatic);
    }

    [Fact]
    public void Unassign_ShouldKeepPosition()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.Unassign();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBe(new Offset(5));
    }

    [Fact]
    public void Revocation_ShouldKeepPositionWithoutSoughtOffsetUntilItEnds()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.BeginRevocation();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBeNull();

        _partition.EndRevocation();

        _partition.Position.ShouldNotBeSameAs(position);
        _partition.Position.Tracker.ShouldBeNull();
    }

    [Fact]
    public void Lose_ShouldKeepPositionWithoutSoughtOffset()
    {
        PartitionPosition position = AssignAndSeek();

        _partition.Lose();

        _partition.Position.ShouldBeSameAs(position);
        position.SoughtOffset.ShouldBeNull();
    }

    [Fact]
    public void StartFromSoughtOffset_ShouldReplacePosition()
    {
        PartitionPosition previousPosition = AssignAndSeek();

        _partition.StartFromSoughtOffset();

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().RestartOffset.ShouldBe(new Offset(5));
        _partition.Position.SoughtOffset.ShouldBeNull();
        _partition.Position.Replacement.ShouldNotBeNull();
    }

    [Fact]
    public void StartOver_ShouldReplacePosition()
    {
        _partition.Assign(10);
        PartitionPosition previousPosition = _partition.Position;

        _partition.StartOver(3);

        _partition.Position.ShouldNotBeSameAs(previousPosition);
        _partition.Position.Tracker.ShouldNotBeNull().StartOffset.ShouldBe(new Offset(3));
        _partition.Position.Replacement.ShouldNotBeNull();
    }

    private PartitionPosition AssignAndSeek()
    {
        _partition.Assign(10);
        _partition.Position.Track(10);
        _partition.Position.Seek(5);

        return _partition.Position;
    }
}
