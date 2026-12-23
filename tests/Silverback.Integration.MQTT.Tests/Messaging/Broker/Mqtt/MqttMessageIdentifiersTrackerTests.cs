// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Packets;
using NSubstitute;
using Shouldly;
using Silverback.Diagnostics;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Behaviors;
using Silverback.Messaging.Broker.Callbacks;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Configuration.Mqtt;
using Silverback.Messaging.Sequences;
using Silverback.Tests.Integration.Mqtt.TestTypes;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Mqtt.Messaging.Broker.Mqtt;

public class MqttMessageIdentifiersTrackerTests
{
    [Fact]
    public void GetRollbackIdentifiers_ShouldReturnSnapshot()
    {
        MqttMessageIdentifiersTracker tracker = new(new ConsumerCollection());
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));

        // Read by the rollback of another sequence while the reader keeps adding messages
        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = tracker.GetRollbackIdentifiers();
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "2"));

        identifiers.ShouldBe([new MqttMessageIdentifier("client", "1")]);
        tracker.GetRollbackIdentifiers().Count.ShouldBe(2);
    }

    [Fact]
    public void GetCommitIdentifiers_ShouldReturnSnapshot()
    {
        MqttMessageIdentifiersTracker tracker = new(new ConsumerCollection());
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));

        IReadOnlyCollection<IBrokerMessageIdentifier> identifiers = tracker.GetCommitIdentifiers();
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "2"));

        identifiers.ShouldBe([new MqttMessageIdentifier("client", "1")]);
    }

    [Fact]
    public void TrackIdentifier_ShouldTrackEachIdentifierOnce()
    {
        MqttMessageIdentifiersTracker tracker = new(new ConsumerCollection());

        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));

        tracker.GetRollbackIdentifiers().ShouldBe([new MqttMessageIdentifier("client", "1")]);
    }

    [Fact]
    public void TrackIdentifier_ShouldTrackWithoutLookingUpConsumers_WhenIdentifierIsNotMqttMessageIdentifier()
    {
        IConsumerCollection consumers = Substitute.For<IConsumerCollection>();
        MqttMessageIdentifiersTracker tracker = new(consumers);

        tracker.TrackIdentifier(new TestOffset("key", "1"));

        tracker.GetCommitIdentifiers().ShouldBe([new TestOffset("key", "1")]);
        consumers.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public void TrackIdentifier_ShouldNotLookUpConsumersAgain_WhenIdentifierIsTrackedAlready()
    {
        IConsumerCollection consumers = Substitute.For<IConsumerCollection>();
        MqttMessageIdentifiersTracker tracker = new(consumers);
        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));
        consumers.ClearReceivedCalls();

        tracker.TrackIdentifier(new MqttMessageIdentifier("client", "1"));

        consumers.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    [SuppressMessage("ReSharper", "NotDisposedResource", Justification = "The enumerator of the array needs no disposal")]
    public async Task TrackIdentifier_ShouldMarkMessageInConsumerProcessingIt()
    {
        TrackingBehavior behavior = new();
        await using MqttClientWrapper client = CreateClient();
        using MqttConsumer otherConsumer = CreateConsumer("other-consumer", client, new TrackingBehavior());
        using MqttConsumer consumer = CreateConsumer("consumer", client, behavior);
        IConsumer[] orderedConsumers = [Substitute.For<IConsumer>(), otherConsumer, consumer];
        IConsumerCollection consumers = Substitute.For<IConsumerCollection>();
        consumers.GetEnumerator().Returns(_ => orderedConsumers.AsEnumerable().GetEnumerator());
        using ConsumerChannel channel = new(1, 0, Substitute.For<ISilverbackLogger>());
        ConsumedApplicationMessage message = new(
            new MqttApplicationMessageReceivedEventArgs(
                "client",
                new MqttApplicationMessage { Topic = "topic", Payload = new ReadOnlySequence<byte>([42]) },
                new MqttPublishPacket(),
                (_, _) => Task.CompletedTask),
            channel,
            0);

        // Tracked while being processed, like a sequence does
        behavior.OnHandle = identifier => new MqttMessageIdentifiersTracker(consumers).TrackIdentifier(identifier);

        await consumer.HandleMessageAsync(message, Substitute.For<ISequenceStore>());

        message.IsTracked.ShouldBeTrue();
    }

    private static MqttClientWrapper CreateClient()
    {
        MqttClientConfiguration configuration = new MqttClientConfigurationBuilder(Substitute.For<IServiceProvider>())
            .ConnectViaTcp("test-broker")
            .WithClientId("client")
            .Consume(endpoint => endpoint.ConsumeFrom("topic"))
            .Build();

        return new MqttClientWrapper(
            "client",
            Substitute.For<IMqttClient>(),
            configuration,
            Substitute.For<IBrokerClientCallbacksInvoker>(),
            TimeProvider.System,
            Substitute.For<ISilverbackLogger>());
    }

    private static MqttConsumer CreateConsumer(string name, MqttClientWrapper client, TrackingBehavior behavior)
    {
        IBrokerBehaviorsProvider<IConsumerBehavior> behaviors = Substitute.For<IBrokerBehaviorsProvider<IConsumerBehavior>>();
        behaviors.GetBehaviorsList().Returns([behavior]);

        return new MqttConsumer(
            name,
            client,
            client.Configuration,
            behaviors,
            MqttServiceProviderHelper.GetSubstitute(),
            Substitute.For<ISilverbackLogger<MqttConsumer>>());
    }

    private sealed class TrackingBehavior : IConsumerBehavior
    {
        public int SortIndex => 0;

        public Action<IBrokerMessageIdentifier>? OnHandle { get; set; }

        public ValueTask HandleAsync(ConsumerPipelineContext context, ConsumerBehaviorHandler next, CancellationToken cancellationToken)
        {
            OnHandle?.Invoke(context.Envelope.BrokerMessageIdentifier);

            return ValueTask.CompletedTask;
        }
    }
}
