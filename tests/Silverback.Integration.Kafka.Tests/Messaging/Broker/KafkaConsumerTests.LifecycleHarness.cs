// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Collections;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Kafka;
using Silverback.Messaging.Configuration.Kafka;
using Silverback.Messaging.Consuming.KafkaOffsetStore;
using Silverback.Messaging.Serialization;
using Silverback.Tests.Integration.Kafka.TestTypes;

namespace Silverback.Tests.Integration.Kafka.Messaging.Broker;

public partial class KafkaConsumerTests
{
    private sealed class LifecycleConsumer : KafkaConsumer
    {
        public LifecycleConsumer(
            IConfluentConsumerWrapper client,
            KafkaConsumerConfiguration configuration,
            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors,
            IBrokerClientCallbacksInvoker callbacksInvoker,
            IKafkaOffsetStoreFactory offsetStoreFactory,
            ISilverbackLogger<KafkaConsumer> logger)
            : base(
                "consumer",
                client,
                configuration,
                behaviors,
                callbacksInvoker,
                offsetStoreFactory,
                ServiceProviderHelper.GetSubstitute(),
                logger)
        {
        }

        public void DisposeForTest(bool disposing) => Dispose(disposing);

        public void CancelProcessingTokenForTest() => CancelProcessingToken();
    }

    // Only the native client, the callbacks and the offset store are scripted: the consumer, its polling loop and its channels are real.
    // The scripted callbacks execute synchronously on the thread calling Consume, as the Confluent client does.
    private sealed class LifecycleHarness : IAsyncDisposable, IConsumerBehavior, ISilverbackLogger<KafkaConsumer>, ILogger
    {
        private readonly ScriptedPolls _polls = new();

        private readonly ConcurrentDictionary<TopicPartition, byte> _paused = new();

        private IReadOnlyCollection<KafkaOffset> _storedOffsets = [];

        private bool _isConsumerDisposed;

        [SuppressMessage("Reliability", "CA2012:Use ValueTasks correctly", Justification = "NSubstitute setup")]
        public LifecycleHarness(Func<KafkaConsumerConfiguration, KafkaConsumerConfiguration>? configure = null)
        {
            Client = Substitute.For<IConfluentConsumerWrapper>();
            Client.Initializing.Returns(new AsyncEvent<BrokerClient>());
            Client.Initialized.Returns(new AsyncEvent<BrokerClient>());
            Client.Disconnecting.Returns(new AsyncEvent<BrokerClient>());
            Client.Status.Returns(_ => Status);
            Client.Assignment.Returns(_ => throw new InvalidOperationException("The native assignment must not be read."));
            Client.Consume(Arg.Any<TimeSpan>()).Returns(call => Positions.Track(_polls.Consume(call.Arg<TimeSpan>())));
            Client.GetPosition(Arg.Any<TopicPartition>()).Returns(call => Positions.Get(call.Arg<TopicPartition>()));
            Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>()))
                .Do(call => Positions.Reset(call.Arg<TopicPartitionOffset>().TopicPartition));

            Client.When(client => client.StoreOffset(Arg.Any<TopicPartitionOffset>())).Do(call =>
            {
                TopicPartitionOffset offset = call.Arg<TopicPartitionOffset>();
                BeforeStore?.Invoke(offset);
                Stored.Enqueue(offset);
            });

            Client.Commit().Returns(_ => Commit(null));
            Client.Commit(Arg.Any<IReadOnlyCollection<TopicPartitionOffset>>())
                .Returns(call => Commit(call.Arg<IReadOnlyCollection<TopicPartitionOffset>>()));

            Client.When(client => client.Seek(Arg.Any<TopicPartitionOffset>())).Do(call => Seeks.Enqueue(call.Arg<TopicPartitionOffset>()));

            Client.When(client => client.Pause(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
            {
                BeforePause?.Invoke();

                TopicPartition[] partitions = [.. call.Arg<IEnumerable<TopicPartition>>()];

                foreach (TopicPartition partition in partitions.Where(partition => partition != PartitionBeingAssigned))
                {
                    _paused[partition] = 0;
                    Pauses.Enqueue(partition);
                }

                if (partitions.Contains(PartitionBeingAssigned))
                {
                    throw new TopicPartitionException(
                    [
                        .. partitions.Select(partition => new TopicPartitionError(
                            partition,
                            new Error(partition == PartitionBeingAssigned ? ErrorCode.Local_UnknownPartition : ErrorCode.NoError)))
                    ]);
                }
            });

            Client.When(client => client.Resume(Arg.Any<IEnumerable<TopicPartition>>())).Do(call =>
            {
                foreach (TopicPartition partition in call.Arg<IEnumerable<TopicPartition>>())
                {
                    _paused.TryRemove(partition, out _);
                    Resumes.Enqueue(partition);
                }
            });

            OffsetStore = Substitute.For<IKafkaOffsetStore>();
            OffsetStore.GetStoredOffsets(Arg.Any<string>()).Returns(_ => _storedOffsets);

            OffsetStoreFactory = Substitute.For<IKafkaOffsetStoreFactory>();
            OffsetStoreFactory.GetStore(Arg.Any<KafkaOffsetStoreSettings>(), Arg.Any<IServiceProvider>()).Returns(_ =>
            {
                BeforeGetStore?.Invoke();

                return OffsetStore;
            });

            CallbacksInvoker.InvokeAsync(
                    Arg.Any<Func<IKafkaConsumerCaughtUpCallback, Task>>(),
                    Arg.Any<IServiceProvider?>(),
                    Arg.Any<bool>())
                .Returns(call => new ValueTask(call.Arg<Func<IKafkaConsumerCaughtUpCallback, Task>>().Invoke(CaughtUpCallback)));

            IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
            behaviors.GetBehaviorsList().Returns([this]);

            KafkaConsumerConfiguration configuration = new()
            {
                GroupId = "tests",
                EnableAutoRecovery = false,
                EnableAutoCommit = false,
                CommitOffsetEach = 1,
                ProcessPartitionsIndependently = true,
                BackpressureLimit = 8,
                MaxDegreeOfParallelism = 100,
                PollingTimeout = TimeSpan.FromMilliseconds(10),
                Endpoints = new ValueReadOnlyCollection<KafkaConsumerEndpointConfiguration>(
                [
                    new KafkaConsumerEndpointConfiguration
                    {
                        Deserializer = new JsonMessageDeserializer<string>(),
                        TopicPartitions = new ValueReadOnlyCollection<TopicPartitionOffset>([new TopicPartitionOffset("topic", Partition.Any, Offset.Unset)])
                    }
                ])
            };

            Consumer = new LifecycleConsumer(
                Client,
                configure?.Invoke(configuration) ?? configuration,
                behaviors,
                CallbacksInvoker,
                OffsetStoreFactory,
                this);
        }

        public LifecycleConsumer Consumer { get; }

        public IConfluentConsumerWrapper Client { get; }

        public IBrokerClientCallbacksInvoker CallbacksInvoker { get; } = Substitute.For<IBrokerClientCallbacksInvoker>();

        public IKafkaConsumerCaughtUpCallback CaughtUpCallback { get; } = Substitute.For<IKafkaConsumerCaughtUpCallback>();

        public IKafkaOffsetStoreFactory OffsetStoreFactory { get; }

        public IKafkaOffsetStore OffsetStore { get; }

        public ClientStatus Status { get; set; } = ClientStatus.Initialized;

        public ScriptedPositions Positions { get; } = new();

        public ConsumerChannelsManager Channels => typeof(KafkaConsumer)
            .GetField("_channelsManager", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .GetValue(Consumer)
            .ShouldBeOfType<ConsumerChannelsManager>();

        public bool IsReaderWaitingForSlot
        {
            get
            {
                SemaphoreSlim semaphore = typeof(ConsumerChannelsManager)
                    .GetField("_messagesLimiterSemaphoreSlim", BindingFlags.Instance | BindingFlags.NonPublic)
                    .ShouldNotBeNull()
                    .GetValue(Channels)
                    .ShouldBeOfType<SemaphoreSlim>();

                // The runtime doesn't expose the queue of the asynchronous waits
                return typeof(SemaphoreSlim)
                    .GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)
                    .ShouldNotBeNull()
                    .GetValue(semaphore) != null;
            }
        }

        // Invoked for each handled record instead of committing it
        public Func<KafkaOffset, CancellationToken, Task>? OnMessage { get; set; }

        // The dropped messages leave the pipeline without an outcome, like when a custom behavior doesn't call the next one
        public Func<KafkaOffset, bool>? IsDropped { get; set; }

        public Action<TopicPartitionOffset>? BeforeStore { get; set; }

        public Action? BeforeGetStore { get; set; }

        public Action? BeforePause { get; set; }

        // Not known to the native client until the assigned callback returns: it pauses the other partitions, but reports an error
        public TopicPartition? PartitionBeingAssigned { get; set; }

        // Invoked with the message by the thread logging it
        public Action<string>? OnLog { get; set; }

        public ConcurrentQueue<KafkaOffset> Handled { get; } = new();

        // The contexts of the handled records
        public ConcurrentQueue<ConsumerPipelineContext> Contexts { get; } = new();

        public ConcurrentQueue<KafkaOffset> HandlerCommits { get; } = new();

        // The offsets committed explicitly, or null for a parameterless commit
        public ConcurrentQueue<IReadOnlyCollection<TopicPartitionOffset>?> Commits { get; } = new();

        public Func<CommittedOffsets>? OnCommit { get; set; }

        public ConcurrentQueue<TopicPartitionOffset> Stored { get; } = new();

        public ConcurrentQueue<TopicPartitionOffset> Seeks { get; } = new();

        public ConcurrentQueue<TopicPartition> Pauses { get; } = new();

        public ConcurrentQueue<TopicPartition> Resumes { get; } = new();

        // The native pause state, which the scripted rebalances don't reset
        public IReadOnlyCollection<TopicPartition> Paused => [.. _paused.Keys];

        public ConcurrentQueue<string> Logs { get; } = new();

        public ConcurrentQueue<string> Errors { get; } = new();

        public int SortIndex => 0;

        public ILogger InnerLogger => this;

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            using CancellationTokenSource timeout = new(Timeout);

            while (!condition())
            {
                await Task.Delay(1, timeout.Token);
            }
        }

        // Whether something is waiting for the task, which the runtime doesn't expose
        public static bool IsAwaited(Task task) =>
            typeof(Task)
                .GetField("m_continuationObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .ShouldNotBeNull()
                .GetValue(task) != null;

        public static TopicPartition ToTopicPartition(int partition) => new("topic", partition);

        public static void WaitForAssignmentLock(KafkaConsumer consumer) =>
            consumer.GetStorableOffsets(
                    ConsumerPipelineContextHelper.CreateSubstitute(consumer: consumer, identifier: new KafkaOffset("not-assigned", 0, 0)),
                    false)
                .ShouldBeEmpty();

        // The restart of a dead channel is detached. A record delivered before it is dropped, and the scripted polls don't repeat it when
        // the channel seeks back.
        public static Task WaitForPendingRestartsAsync(ConsumerChannelsManager channels) =>
            WaitUntilAsync(() => channels.GetRegisteredChannels()
                .All(channel => !channel.IsEnding || channel.Incarnation is not { Dead.IsCompleted: true }));

        public void SetStoredOffsets(params KafkaOffset[] offsets) => _storedOffsets = offsets;

        // The commits run in the background: the delay lets an unexpected one show up
        public async Task ShouldHaveCommittedAsync(int count)
        {
            await WaitUntilAsync(() => Commits.Count >= count);
            await Task.Delay(20);

            Commits.Count.ShouldBe(count);
        }

        public Task StartAsync(params int[] partitions) =>
            StartAsync([.. partitions.Select(partition => new TopicPartitionOffset("topic", partition, 0))]);

        public async Task StartAsync(IReadOnlyCollection<TopicPartitionOffset> offsets)
        {
            await Consumer.StartAsync();
            await PollAsync(() =>
            {
                AssignOffsets(offsets);

                return null;
            });
        }

        // Starts the stopped consumer again
        public async Task StartAgainAsync()
        {
            // The loop being stopped might still poll once
            int loopsCount = CountConsumeLoops();
            await Consumer.StartAsync().AsTask().WaitAsync(Timeout);
            await WaitUntilAsync(() => CountConsumeLoops() > loopsCount);
            await WaitUntilRestartedAsync();
        }

        // Bounded, for the test to fail instead of blocking if the seek waits for the processing
        public void Seek(TopicPartitionOffset offset) =>
            Task.Run(() => Consumer.Seek(offset)).WaitAsync(Timeout).GetAwaiter().GetResult();

        // Every ended channel is replaced, either by its restart or by the new consume loop, and the seeks are followed by another poll
        public async Task WaitUntilRestartedAsync()
        {
            await WaitUntilAsync(() => Channels.GetRegisteredChannels().All(channel => !channel.IsEnding));

            // The ended channel is unregistered and replaced while holding the lock that this call waits for
            WaitForAssignmentLock(Consumer);

            await PollAsync(() => null);
        }

        public void AssignOffsets(IReadOnlyCollection<TopicPartitionOffset> offsets)
        {
            Consumer.OnPartitionsAssigning([.. offsets.Select(offset => offset.TopicPartition)]);
            Consumer.OnPartitionsAssigned(offsets);
        }

        public void Revoke(params int[] partitions) =>
            Consumer.OnPartitionsRevoked([.. partitions.Select(partition => new TopicPartitionOffset("topic", partition, Offset.Unset))]);

        public void Lose(params int[] partitions) =>
            Consumer.OnPartitionsLost([.. partitions.Select(partition => new TopicPartitionOffset("topic", partition, Offset.Unset))]);

        public Task PollAsync(Func<ConsumeResult<byte[]?, byte[]?>?> poll)
        {
            TaskCompletionSource<bool> done = NewSignal();
            _polls.Add(() =>
            {
                try
                {
                    ConsumeResult<byte[]?, byte[]?>? record = poll();
                    done.TrySetResult(true);

                    return record;
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);

                    throw;
                }
            });

            return done.Task.WaitAsync(Timeout);
        }

        public async Task DeliverAsync(params (int Partition, long Offset)[] records)
        {
            foreach ((int partition, long offset) in records)
            {
                await PollAsync(() => new ConsumeResult<byte[]?, byte[]?>
                {
                    TopicPartitionOffset = new TopicPartitionOffset("topic", partition, offset),
                    Message = new Message<byte[]?, byte[]?>
                    {
                        Value = [1],
                        Headers = []
                    }
                });
            }

            // The next native Consume cannot execute until the previous returned record has been enqueued
            await PollAsync(() => null);
        }

        public async Task DeliverEndOfPartitionAsync(int partition, long offset)
        {
            await PollAsync(() => new ConsumeResult<byte[]?, byte[]?>
            {
                IsPartitionEOF = true,
                TopicPartitionOffset = new TopicPartitionOffset("topic", partition, offset)
            });

            // The next native Consume cannot execute until the previous returned result has been processed
            await PollAsync(() => null);
        }

        // The reader starts reading the next record only once the catch-up checks of the end of the partition are completed
        public Task WaitUntilEndOfPartitionIsReadAsync(int partition, long offset) =>
            WaitUntilAsync(() => Logs
                .SkipWhile(log => !log.StartsWith($"Partition EOF reached: topic[{partition}]@{offset}", StringComparison.Ordinal))
                .Skip(1)
                .Any(log => log.StartsWith("Reading channel", StringComparison.Ordinal)));

        public ConsumerPipelineContext GetContext(int partition, long offset) =>
            Contexts.Last(context => context.Envelope.BrokerMessageIdentifier.Equals(new KafkaOffset("topic", partition, offset)));

        public PartitionChannel GetChannel(int partition) => Channels.GetChannel(ToTopicPartition(partition)).ShouldNotBeNull();

        // Tracked right before the record is written to the channel
        public long? GetLastPolledOffset(int partition) => GetState(partition).Position.Tracker?.ExpectedOffset?.Value - 1;

        public PartitionState GetState(int partition) => typeof(KafkaConsumer)
            .GetField("_partitions", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .GetValue(Consumer)
            .ShouldBeOfType<PartitionStates>()
            .GetOrAdd(ToTopicPartition(partition));

        public bool IsPartitionCaughtUp(int partition) => GetCatchUpTracker(Consumer).IsPartitionCaughtUp(ToTopicPartition(partition));

        public void DisposeConsumer(bool disposing = true)
        {
            Consumer.DisposeForTest(disposing);
            _isConsumerDisposed |= disposing;
        }

        // A static assignment raises no callback
        public async ValueTask RaiseClientInitializedAsync(params TopicPartitionOffset[] staticOffsets)
        {
            await WaitForPendingRestartsAsync(Channels);

            BrokerClient client = Substitute.For<BrokerClient>("client", TimeProvider.System, Substitute.For<ISilverbackLogger>());
            await Client.Initializing.InvokeAsync(client);

            if (staticOffsets.Length > 0)
                Consumer.ResetAssignment(staticOffsets);

            await Client.Initialized.InvokeAsync(client);
        }

        public async ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            using (context)
            {
                KafkaOffset offset = (KafkaOffset)context.Envelope.BrokerMessageIdentifier;
                Contexts.Enqueue(context);
                Handled.Enqueue(offset);

                if (IsDropped?.Invoke(offset) == true)
                    return;

                if (OnMessage != null)
                {
                    await OnMessage(offset, cancellationToken);

                    // Not resolved unless the test commits it
                    context.ReportOutcome(DeliveryOutcome.Released);

                    return;
                }

                await Consumer.CommitAsync(offset);
                context.ReportOutcome(DeliveryOutcome.Committed);
                HandlerCommits.Enqueue(offset);
            }
        }

        public async ValueTask DisposeAsync()
        {
            OnLog = null;
            Status = ClientStatus.Initialized;

            if (!_isConsumerDisposed)
            {
                await Task.Run(() => Consumer.StopAsync().AsTask()).WaitAsync(Timeout);
                await Task.Run(Consumer.Dispose).WaitAsync(Timeout);
            }

            _polls.Dispose();
        }

        public bool IsEnabled(LogEvent logEvent) => true;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string text = formatter(state, exception);

            // Errors first: a test waiting for a log may then check the errors
            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(text);

            Logs.Enqueue(text);
            OnLog?.Invoke(text);
        }

        public bool HasLog(string prefix) => Logs.Any(log => log.StartsWith(prefix, StringComparison.Ordinal));

        private CommittedOffsets Commit(IReadOnlyCollection<TopicPartitionOffset>? offsets)
        {
            // Read first, since a test can replace it as soon as the commit is recorded
            Func<CommittedOffsets>? onCommit = OnCommit;
            Commits.Enqueue(offsets);

            return onCommit?.Invoke() ?? new CommittedOffsets([], new Error(ErrorCode.NoError));
        }

        private int CountConsumeLoops() => Logs.Count(log => log.StartsWith("Starting consume loop", StringComparison.Ordinal));
    }
}
