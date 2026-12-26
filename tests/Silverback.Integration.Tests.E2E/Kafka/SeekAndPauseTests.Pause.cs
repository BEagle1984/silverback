// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Shouldly;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Kafka;

public partial class SeekAndPauseTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Pause_ShouldKeepPartitionPausedUntilResumed_WhenChannelIsRestarted(int? soughtOffset, bool isStoppedAndStarted)
    {
        TopicPartition partition = new(DefaultTopicName, 0);
        await RunAsync<TestEventOne>(
            HandleAsync,
            configureEndpoint: endpoint => endpoint.OnError(policy => policy.Retry(5)));

        async Task HandleAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            _received.Enqueue(message.ContentEventOne!);

            if (message.ContentEventOne != "1" || !_processingStarted.TrySetResult())
                return;

            await WaitForReleaseAsync();

            throw new InvalidOperationException("Test");
        }

        await ProduceAsync("0", "1", "2");
        await _processingStarted.Task.WaitAsync(Timeout);

        Consumer.Pause([partition]);
        _releaseProcessing.SetResult();

        // The retry restarts the partition
        await Task.Delay(200);

        if (soughtOffset != null)
        {
            Consumer.Seek(new TopicPartitionOffset(partition, soughtOffset.Value));
            await Task.Delay(200);
        }

        if (isStoppedAndStarted)
        {
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await Task.Delay(200);
        }

        _received.ShouldBe(["0", "1"]);

        Consumer.Resume([partition]);

        await WaitForMessagesAsync(["0", "1", .. GetContents(soughtOffset ?? 1, 2)]);
        await WaitUntilAsync(() => CommittedOffsetsCount == 3);
    }
}
