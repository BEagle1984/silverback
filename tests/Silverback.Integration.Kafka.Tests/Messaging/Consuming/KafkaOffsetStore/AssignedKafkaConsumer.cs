// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using NSubstitute;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Sequences;
using Silverback.Messaging.Serialization;

namespace Silverback.Tests.Integration.Kafka.Messaging.Consuming.KafkaOffsetStore;

// A real KafkaConsumer whose native client is a substitute. Once started, it reads the partitions of the specified records and it's processing
// the first one of them, while the others are waiting.
internal sealed class AssignedKafkaConsumer : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Never set: the native poll waits until its timeout and returns nothing
    private readonly ManualResetEventSlim _pollWaitHandle = new();

    private readonly TaskCompletionSource _allPolled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource<ConsumerPipelineContext> _firstProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _isStarted;

    [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
    public AssignedKafkaConsumer(KafkaConsumerConfiguration configuration, params KafkaOffset[] records)
    {
        Queue<KafkaOffset> recordsToPoll = new(records);
        IConfluentConsumerWrapper client = Substitute.For<IConfluentConsumerWrapper>();
        client.Initializing.Returns(new AsyncEvent<BrokerClient>());
        client.Initialized.Returns(new AsyncEvent<BrokerClient>());
        client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
        client.Status.Returns(ClientStatus.Initialized);
        client.Consume(Arg.Any<TimeSpan>()).Returns(call =>
        {
            if (recordsToPoll.TryDequeue(out KafkaOffset? offset))
            {
                return new ConsumeResult<byte[]?, byte[]?>
                {
                    TopicPartitionOffset = new TopicPartitionOffset(offset.TopicPartition, offset.Offset),
                    Message = new Message<byte[]?, byte[]?> { Headers = [] }
                };
            }

            _allPolled.TrySetResult();
            _pollWaitHandle.Wait(call.Arg<TimeSpan>());

            return null;
        });

        IKafkaOffsetStore offsetStore = Substitute.For<IKafkaOffsetStore>();
        offsetStore.GetStoredOffsets(Arg.Any<string>()).Returns([]);
        IKafkaOffsetStoreFactory offsetStoreFactory = Substitute.For<IKafkaOffsetStoreFactory>();
        offsetStoreFactory.GetStore(Arg.Any<KafkaOffsetStoreSettings>(), Arg.Any<IServiceProvider>()).Returns(offsetStore);

        IConsumerBehavior behavior = Substitute.For<IConsumerBehavior>();
        behavior.HandleAsync(Arg.Any<ConsumerPipelineContext>(), Arg.Any<ConsumerBehaviorHandler>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _firstProcessing.TrySetResult(call.Arg<ConsumerPipelineContext>());

                return new ValueTask(_release.Task.WaitAsync(Timeout));
            });
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviorsProvider = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviorsProvider.GetBehaviorsList().Returns([behavior]);

        TopicPartition[] assignment = [.. records.Select(record => record.TopicPartition).Distinct()];

        Consumer = new KafkaConsumer(
            "consumer1",
            client,
            configuration with
            {
                PollingTimeout = TimeSpan.FromMilliseconds(10),
                ProcessPartitionsIndependently = false,
                Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                [
                    new KafkaConsumerEndpointConfiguration
                    {
                        Deserializer = new JsonMessageDeserializer<string>(),
                        TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>(
                            [.. assignment.Select(partition => new TopicPartitionOffset(partition, Offset.Unset))])
                    }
                ])
            },
            behaviorsProvider,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            offsetStoreFactory,
            ServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<KafkaConsumer>>());
        Consumer.ResetAssignment([.. assignment.Select(topicPartition => new TopicPartitionOffset(topicPartition, Offset.Unset))]);
    }

    public KafkaConsumer Consumer { get; }

    // For the contexts created by the tests to be the ones of the messages being processed
    public SequenceStore SequenceStore { get; } = new(Substitute.For<ISilverbackLogger>());

    public async Task StartAsync()
    {
        await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
        _isStarted = true;

        await _allPolled.Task.WaitAsync(Timeout);

        if (Consumer.Configuration.Endpoints.Single().TopicPartitions.Count > 0)
            SequenceStore.Incarnation = (await _firstProcessing.Task.WaitAsync(Timeout)).Incarnation;
    }

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();

        if (_isStarted)
            await Consumer.StopAsync().AsTask().WaitAsync(Timeout);

        await Task.Run(Consumer.Dispose).WaitAsync(Timeout);
        _pollWaitHandle.Dispose();
    }
}
