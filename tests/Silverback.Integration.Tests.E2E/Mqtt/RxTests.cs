// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

// Cover the Rx pipelines recommended by the Rx guide, which the subscribers apply to the plain streams
public class RxTests : MqttTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public RxTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage("Major Code Smell", "S2925:\"Thread.Sleep\" should not be used in tests", Justification = "The synchronous handler must block the thread to let a premature acknowledgment happen.")]
    public async Task Streaming_ShouldAcknowledgeEachMessageOnceNextIsRequested_WhenSubscribingToObservable(bool isBehindOperator)
    {
        TestingCollection<string?> receivedMessages = [];
        TestingCollection<int> pendingMessagesCounts = [];
        using ManualResetEventSlim allProducedEvent = new();

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleUnboundedStream));

        void HandleUnboundedStream(IEnumerable<TestEventOne> stream)
        {
            IObservable<TestEventOne> observable = stream.ToObservable();

            if (isBehindOperator)
            {
                observable
                    .Where(message => message.ContentEventOne != "0")
                    .Select(message => message.ContentEventOne)
                    .Subscribe(HandleContent);
            }
            else
            {
                observable.Subscribe(message => HandleContent(message.ContentEventOne));
            }
        }

        void HandleContent(string? content)
        {
            allProducedEvent.Wait(Timeout).ShouldBeTrue();

            // Leave the time to acknowledge the message too early
            Thread.Sleep(20);

            // The previous message is acknowledged in the background
            SpinWait.SpinUntil(() => DefaultClientSession.GetPendingMessagesCount() == 15 - receivedMessages.Count, Timeout);

            pendingMessagesCounts.Add(DefaultClientSession.GetPendingMessagesCount());
            receivedMessages.Add(content);
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 15; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        allProducedEvent.Set();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        receivedMessages.ShouldBe(Enumerable.Range(1, 15).Select(i => $"{i}"));

        // While a message is handled, all the previous ones are acknowledged, but not the message itself
        pendingMessagesCounts.ShouldBe(Enumerable.Range(1, 15).Reverse());
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("Subscribe", 1)]
    [InlineData("Subscribe", 2)]
    [InlineData("SelectAndSubscribe", 1)]
    [InlineData("SelectAndSubscribe", 2)]
    [InlineData("FailingSelect", 1)]
    [InlineData("FailingSelect", 2)]
    [InlineData("SelectMany", 1)]
    [InlineData("SelectMany", 2)]
    [InlineData("SelectManyObservable", 1)]
    [InlineData("SelectManyObservable", 2)]
    public async Task Streaming_ShouldStopConsumerWithoutAcknowledgingFailedMessage_WhenObserverThrows(string pipeline, int failingMessageNumber)
    {
        int receivedMessages = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleUnboundedStream));

        void HandleUnboundedStream(IEnumerable<TestEventOne> stream)
        {
            IObservable<TestEventOne> observable = stream.ToObservable();

            switch (pipeline)
            {
                case "Subscribe":
                    observable.Subscribe(message => HandleMessage(message));
                    break;
                case "SelectAndSubscribe":
                    observable.Select(message => message).Subscribe(message => HandleMessage(message));
                    break;
                case "FailingSelect":
                    observable.Select(HandleMessage).Subscribe(_ => { });
                    break;
                case "SelectMany":
                    // Fail on the last item of the message: the next message must not be requested after the first item
                    observable
                        .SelectMany(message => new[] { () => message, () => HandleMessage(message) })
                        .Subscribe(handleItem => handleItem());
                    break;
                case "SelectManyObservable":
                    observable
                        .SelectMany(message => Observable.Range(1, 2, Scheduler.Immediate).Select(item => (Message: message, Item: item)))
                        .Where(tuple => tuple.Item == 2)
                        .Subscribe(tuple => HandleMessage(tuple.Message));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(pipeline), pipeline, "Unexpected pipeline.");
            }
        }

        TestEventOne HandleMessage(TestEventOne message) =>
            Interlocked.Increment(ref receivedMessages) == failingMessageNumber
                ? throw new InvalidOperationException("Test")
                : message;

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        MqttConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(failingMessageNumber);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(3 - (failingMessageNumber - 1));
    }

    [Fact]
    public async Task Streaming_ShouldThrowOperationCanceledException_WhenDisconnectingWhileSubscribedToObservable()
    {
        TestingCollection<TestEventOne> receivedMessages = [];
        TaskCompletionSource<Exception?> subscriberExceptionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleUnboundedStream));

        void HandleUnboundedStream(IEnumerable<TestEventOne> stream)
        {
            Exception? exception = Record.Exception(() => stream.ToObservable().Subscribe(receivedMessages.Add));
            subscriberExceptionSource.SetResult(exception);

            if (exception != null)
                throw exception;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await Helper.WaitUntilAllMessagesAreConsumedAsync();
        receivedMessages.Count.ShouldBe(2);
        subscriberExceptionSource.Task.IsCompleted.ShouldBeFalse();

        await Helper.GetConsumerForEndpoint(DefaultTopicName).Client.DisconnectAsync();

        Exception? subscriberException = await subscriberExceptionSource.Task.WaitAsync(Timeout);
        subscriberException.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
        receivedMessages.Count.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("Subscribe")]
    [InlineData("Buffer")]
    [InlineData("Publish")]
    public async Task Batch_ShouldAcknowledgeOnceWholeBatchIsProcessed_WhenSubscribingToObservable(string pipeline)
    {
        TestingCollection<string?> processedMessages = [];
        TestingCollection<int> pendingMessagesCounts = [];
        using ManualResetEventSlim allProducedEvent = new();
        int completedBatches = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(5, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleBatch));

        void HandleBatch(IEnumerable<TestEventOne> batch)
        {
            IObservable<TestEventOne> observable = batch.ToObservable();

            switch (pipeline)
            {
                case "Subscribe":
                    observable.Subscribe(HandleMessage, HandleCompleted);
                    break;
                case "Buffer":
                    observable.Buffer(2).Subscribe(messages => messages.ToList().ForEach(HandleMessage), HandleCompleted);
                    break;
                case "Publish":
                    observable
                        .Publish(shared => shared
                            .Where(message => message.ContentEventOne == "1")
                            .Merge(shared.Where(message => message.ContentEventOne != "1")))
                        .Subscribe(HandleMessage, HandleCompleted);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(pipeline), pipeline, "Unexpected pipeline.");
            }
        }

        void HandleCompleted() => Interlocked.Increment(ref completedBatches);

        void HandleMessage(TestEventOne message)
        {
            allProducedEvent.Wait(Timeout).ShouldBeTrue();
            pendingMessagesCounts.Add(DefaultClientSession.GetPendingMessagesCount());
            processedMessages.Add(message.ContentEventOne);
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 5; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        allProducedEvent.Set();
        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        processedMessages.ShouldBe(Enumerable.Range(1, 5).Select(i => $"{i}"));
        pendingMessagesCounts.ShouldAllBe(count => count == 5);
        completedBatches.ShouldBe(1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Theory]
    [InlineData("Subscribe", 2)]
    [InlineData("SelectAndSubscribe", 2)]
    [InlineData("ToList", 2)]
    [InlineData("GroupBy", 2)]
    [InlineData("OnCompleted", 3)]
    public async Task Batch_ShouldStopConsumerWithoutAcknowledging_WhenObserverThrows(string pipeline, int expectedReceivedMessages)
    {
        TestingCollection<string?> receivedMessages = [];
        bool hasObserverThrown = false;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleBatch));

        void HandleBatch(IEnumerable<TestEventOne> batch)
        {
            IObservable<TestEventOne> observable = batch.ToObservable();

            switch (pipeline)
            {
                case "Subscribe":
                    observable.Subscribe(HandleMessage);
                    break;
                case "SelectAndSubscribe":
                    observable.Select(message => message).Subscribe(HandleMessage);
                    break;
                case "ToList":
                    observable.ToList().Subscribe(messages => messages.ToList().ForEach(HandleMessage));
                    break;
                case "GroupBy":
                    observable
                        .GroupBy(message => message.ContentEventOne)
                        .SelectMany(group => group.Do(HandleMessage))
                        .Subscribe(_ => { });
                    break;
                case "OnCompleted":
                    observable.Subscribe(
                        message => receivedMessages.Add(message.ContentEventOne),
                        ThrowFromObserver);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(pipeline), pipeline, "Unexpected pipeline.");
            }
        }

        void HandleMessage(TestEventOne message)
        {
            receivedMessages.Add(message.ContentEventOne);

            if (message.ContentEventOne == "2")
                ThrowFromObserver();
        }

        void ThrowFromObserver()
        {
            hasObserverThrown = true;
            throw new InvalidOperationException("Test");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);

        for (int i = 1; i <= 3; i++)
        {
            await producer.ProduceAsync(new TestEventOne { ContentEventOne = $"{i}" });
        }

        MqttConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>().Single();
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);

        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        receivedMessages.ShouldBe(Enumerable.Range(1, expectedReceivedMessages).Select(i => $"{i}"));
        hasObserverThrown.ShouldBeTrue();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(3);
    }

    [Fact]
    public async Task Batch_ShouldThrowOperationCanceledExceptionWithoutAcknowledging_WhenDisconnectingWhileSubscribedToObservable()
    {
        TestingCollection<TestEventOne> receivedMessages = [];
        TaskCompletionSource<Exception?> subscriberExceptionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .EnableBatchProcessing(3, TimeSpan.FromMinutes(5)))))
            .AddDelegateSubscriber<IEnumerable<TestEventOne>>(HandleBatch));

        void HandleBatch(IEnumerable<TestEventOne> batch)
        {
            Exception? exception = Record.Exception(() => batch.ToObservable().Subscribe(receivedMessages.Add));
            subscriberExceptionSource.SetResult(exception);

            if (exception != null)
                throw exception;
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne());
        await producer.ProduceAsync(new TestEventOne());

        await AsyncTestingUtil.WaitAsync(() => receivedMessages.Count == 2);
        receivedMessages.Count.ShouldBe(2);

        await Helper.GetConsumerForEndpoint(DefaultTopicName).Client.DisconnectAsync();

        Exception? subscriberException = await subscriberExceptionSource.Task.WaitAsync(Timeout);
        subscriberException.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(2);
    }
}
