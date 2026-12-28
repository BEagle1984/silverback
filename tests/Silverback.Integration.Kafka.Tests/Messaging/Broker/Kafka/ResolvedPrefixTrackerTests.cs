// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Shouldly;
using Silverback.Messaging.Broker.Kafka;
using Xunit;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker.Kafka;

public class ResolvedPrefixTrackerTests
{
    private readonly ResolvedPrefixTracker _tracker = new();

    [Fact]
    public void CheckStoredOffset_ShouldReturnNull_WhenNothingIsTracked() => _tracker.CheckStoredOffset(42).ShouldBeNull();

    [Fact]
    public void CheckStoredOffset_ShouldReturnFirstUnresolvedOffset()
    {
        Track(10, 11, 13);
        _tracker.Resolve(11);

        _tracker.CheckStoredOffset(42).ShouldBe(10);

        _tracker.Resolve(10);

        _tracker.CheckStoredOffset(42).ShouldBe(13);
    }

    [Fact]
    public void CheckStoredOffset_ShouldReturnOffsetAfterLastTrackedOne_WhenAllAreResolved()
    {
        Track(10, 13);
        _tracker.Resolve(13);
        _tracker.Resolve(10);

        _tracker.CheckStoredOffset(14).ShouldBeNull();
        _tracker.CheckStoredOffset(15).ShouldBe(14);
    }

    [Fact]
    public void Resolve_ShouldIgnoreUnknownOffset()
    {
        Track(10);

        _tracker.Resolve(42);

        _tracker.CheckStoredOffset(11).ShouldBe(10);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    public void CheckStoredOffset_ShouldReturnNull_WhenOffsetIsNotPastPrefix(long offset)
    {
        Track(10, 11);
        _tracker.Resolve(10);

        _tracker.CheckStoredOffset(offset).ShouldBeNull();
    }

    [Fact]
    public void CheckStoredOffset_ShouldReturnPrefixOnlyOnce_WhenOffsetIsPastIt()
    {
        Track(10, 11, 12, 13);
        _tracker.Resolve(11);

        _tracker.CheckStoredOffset(12).ShouldBe(10);
        _tracker.CheckStoredOffset(13).ShouldBeNull();

        _tracker.Resolve(10);

        _tracker.CheckStoredOffset(13).ShouldBe(12);
    }

    // The consume loop tracks the records while the processing resolves the previous ones
    [Fact]
    public async Task TrackAndResolve_ShouldKeepUnresolvedOffsets_WhenCalledConcurrently()
    {
        const int count = 50_000;
        TrackRange(0);

        await Task.WhenAll(Task.Run(() => TrackRange(count)), Task.Run(() => ResolveRange(0))).WaitAsync(TimeSpan.FromSeconds(30));

        _tracker.CheckStoredOffset((count * 2) + 1).ShouldBe(count);

        ResolveRange(count);

        _tracker.CheckStoredOffset((count * 2) + 1).ShouldBe(count * 2);

        void TrackRange(int start)
        {
            for (int i = start; i < start + count; i++)
            {
                _tracker.Track(i);
            }
        }

        void ResolveRange(int start)
        {
            for (int i = start; i < start + count; i++)
            {
                _tracker.Resolve(i);
            }
        }
    }

    private void Track(params long[] offsets)
    {
        foreach (long offset in offsets)
        {
            _tracker.Track(offset);
        }
    }
}
