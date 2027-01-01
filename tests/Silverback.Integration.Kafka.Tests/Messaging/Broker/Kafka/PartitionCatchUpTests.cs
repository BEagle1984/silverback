// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class PartitionCatchUpTests
{
    private readonly PartitionCatchUp _catchUp = new();

    [Fact]
    public void LastPolledOffset_ShouldReturnHighestOffset()
    {
        _catchUp.LastPolledOffset.ShouldBeNull();

        _catchUp.OnRecordPolled(3);
        _catchUp.OnRecordPolled(7);
        _catchUp.SetEnd(8);
        _catchUp.OnRecordPolled(5);

        _catchUp.LastPolledOffset.ShouldBe(7);
    }

    [Fact]
    public void End_ShouldReturnFirstEnd()
    {
        _catchUp.End.ShouldBeNull();

        _catchUp.SetEnd(4);
        _catchUp.SetEnd(6);

        _catchUp.End.ShouldBe(new Offset(4));
        _catchUp.IsCaughtUp.ShouldBeFalse();
        _catchUp.MustBeConsumed.ShouldBeTrue();
    }

    [Fact]
    public void ForgetEnd_ShouldLetNewEndBeSet()
    {
        _catchUp.OnRecordPolled(9);
        _catchUp.SetEnd(10);

        _catchUp.ForgetEnd();

        _catchUp.End.ShouldBeNull();
        _catchUp.LastPolledOffset.ShouldBeNull();

        _catchUp.SetEnd(2);

        _catchUp.End.ShouldBe(new Offset(2));
    }

    [Fact]
    public void ForgetEnd_ShouldRequireResumedPartitionToStopAtNewEnd()
    {
        _catchUp.SetEnd(4);
        _catchUp.TryStopAtEnd();
        _catchUp.OnResumed();

        _catchUp.ForgetEnd();
        _catchUp.SetEnd(1);

        _catchUp.TryStopAtEnd().ShouldBeTrue();
    }

    // It can be replayed, or its offsets can start over
    [Fact]
    public void MarkCaughtUp_ShouldKeepTrackingPartition()
    {
        _catchUp.SetEnd(4);

        _catchUp.MarkCaughtUp();
        _catchUp.OnRecordPolled(4);

        _catchUp.IsCaughtUp.ShouldBeTrue();
        _catchUp.MustBeConsumed.ShouldBeFalse();
        _catchUp.End.ShouldBe(new Offset(4));
        _catchUp.LastPolledOffset.ShouldBe(4);

        _catchUp.ForgetEnd();
        _catchUp.SetEnd(1);

        _catchUp.MustBeConsumed.ShouldBeFalse();
        _catchUp.End.ShouldBe(new Offset(1));
    }

    [Fact]
    public void TryStopAtEnd_ShouldRequirePartitionToBeConsumedAgain_ButNotForConsumer()
    {
        _catchUp.SetEnd(4);
        _catchUp.MarkCaughtUp();

        _catchUp.TryStopAtEnd().ShouldBeTrue();

        _catchUp.MustBeConsumed.ShouldBeTrue();
        _catchUp.IsCaughtUp.ShouldBeTrue();

        _catchUp.MarkCaughtUp();

        _catchUp.MustBeConsumed.ShouldBeFalse();
    }

    // The pause might have been lifted, but not by the user
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryStopAtEnd_ShouldReturnTrue_UntilResumedAtEnd(bool isEndReachedAgain)
    {
        _catchUp.OnResumed();
        _catchUp.SetEnd(4);
        _catchUp.OnResumed();
        _catchUp.TryStopAtEnd().ShouldBeTrue();

        if (isEndReachedAgain)
            _catchUp.TryStopAtEnd().ShouldBeTrue();

        _catchUp.OnResumed();

        _catchUp.TryStopAtEnd().ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(-1, false)] // End
    [InlineData(-2, false)] // Beginning
    [InlineData(-2001, false)]
    public void TryStopAtEnd_ShouldReturnTrueAgain_WhenResumedPartitionIsSoughtBack(long offset, bool expected)
    {
        _catchUp.SetEnd(4);
        _catchUp.TryStopAtEnd();
        _catchUp.OnResumed();

        _catchUp.OnSought(offset);

        _catchUp.TryStopAtEnd().ShouldBe(expected);
    }

    // Resuming the partition while it's read up to its end doesn't let it be consumed past it. While the client looks up the offset, nothing
    // tells yet whether it precedes the end.
    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(-1, false)] // End
    [InlineData(-2, false)] // Beginning
    public void OnResumed_ShouldLetPartitionBeConsumedPastEnd_UnlessSoughtBack(long offset, bool expected)
    {
        _catchUp.SetEnd(4);
        _catchUp.OnSought(0);
        _catchUp.OnSought(offset);

        _catchUp.OnResumed();

        _catchUp.TryStopAtEnd().ShouldBe(expected);
    }

    [Fact]
    public void TryStopAtEnd_ShouldReturnTrue_WhenPartitionIsSoughtAndResumedBeforeEndIsKnown()
    {
        _catchUp.OnSought(Offset.End);
        _catchUp.OnResumed();
        _catchUp.SetEnd(4);

        _catchUp.TryStopAtEnd().ShouldBeTrue();
    }
}
