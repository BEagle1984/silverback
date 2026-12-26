// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Tests.Integration.E2E.TestTypes.Logging;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Silverback.Tests.Integration.E2E.Util;
using Silverback.Util;
using Xunit;

namespace Silverback.Tests.Integration.E2E.Mqtt;

public partial class ErrorPoliciesTests
{
    [Fact]
    public async Task RetryPolicy_ShouldRetryProcessingMultipleTimes()
    {
        TestEventOne message = new() { ContentEventOne = "Hello E2E!" };
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(IIntegrationEvent unused)
        {
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(message);

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
        tryCount.ShouldBe(11);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(11);
        Helper.Spy.InboundEnvelopes.ForEach(envelope => envelope.Message.ShouldBeEquivalentTo(message));
    }

    [Fact]
    public async Task RetryPolicy_ShouldCommit_WhenSuccessfulAfterSomeRetries()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(IIntegrationEvent message)
        {
            tryCount++;
            if (tryCount != 3)
                throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(3);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task RetryPolicy_ShouldNotCommit_WhenStillFailingAfterRetries()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .RequestPersistentSession()
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .WithAtLeastOnceQoS()
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(IIntegrationEvent message)
        {
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(11);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);
    }

    [Fact]
    public async Task RetryPolicy_ShouldRetryEncryptedMessageMultipleTimes()
    {
        TestEventOne message = new() { ContentEventOne = "Hello E2E!" };
        Stream rawMessage = await DefaultSerializers.Json.SerializeAsync(message);
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Produce<IIntegrationEvent>(endpoint => endpoint
                        .ProduceTo(DefaultTopicName)
                        .EncryptUsingAes(AesEncryptionKey))
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .DecryptUsingAes(AesEncryptionKey)
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(IIntegrationEvent unused)
        {
            tryCount++;
            if (tryCount != 3)
                throw new InvalidOperationException("Retry!");
        }

        IPublisher publisher = Host.ServiceProvider.GetRequiredService<IPublisher>();
        await publisher.PublishEventAsync(message);

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        Helper.Spy.OutboundEnvelopes.Count.ShouldBe(1);
        Helper.Spy.OutboundEnvelopes[0].RawMessage.ReadAll().ShouldNotBe(rawMessage.ReReadAll());
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(3);
        Helper.Spy.InboundEnvelopes.ForEach(envelope => envelope.Message.ShouldBeEquivalentTo(message));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task RetryPolicy_ShouldStopConsumer_WhenStillFailingAfterRetries()
    {
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent>(HandleMessage)
            .AddIntegrationSpy());

        void HandleMessage(IIntegrationEvent message)
        {
            tryCount++;
            throw new InvalidOperationException("Retry!");
        }

        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });

        await Helper.WaitUntilAllMessagesAreConsumedAsync();

        tryCount.ShouldBe(11);

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);

        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Fact]
    public async Task RetryPolicy_ShouldRetryAfterRestart_WhenStopCancelsProcessing()
    {
        int tryCount = 0;
        TaskCompletionSource<bool> processingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume(endpoint => endpoint
                        .ConsumeFrom(DefaultTopicName)
                        .OnError(policy => policy.Retry(10)))))
            .AddDelegateSubscriber<IIntegrationEvent, CancellationToken>(HandleMessageAsync)
            .AddIntegrationSpy());

        async Task HandleMessageAsync(IIntegrationEvent message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref tryCount) > 1)
                return;

            processingStarted.TrySetResult(true);

            // The first attempt fails because the stop cancels it
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });
        await processingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await consumer.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await consumer.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

        tryCount.ShouldBe(2);
        Helper.Spy.InboundEnvelopes.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("disconnect")]
    public async Task RetryPolicy_ShouldNotDelayEnding_WhenWaitingBeforeRetrying(string trigger)
    {
        LogEventsCollector logEventsCollector = new();
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging(logging => logging.AddProvider(logEventsCollector).SetMinimumLevel(LogLevel.Trace))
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
                        .OnError(policy => policy.Retry(10, retry => retry.WithInterval(TimeSpan.FromMinutes(1)))))))
            .AddDelegateSubscriber<TestEventOne>(HandleMessage));

        void HandleMessage(TestEventOne message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("Retry!");
        }

        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        IProducer producer = Helper.GetProducerForEndpoint(DefaultTopicName);
        await producer.ProduceAsync(new TestEventOne { ContentEventOne = "Hello E2E!" });

        await AsyncTestingUtil.WaitAsync(logEventsCollector.ContainsRetryDelayWaiting);
        logEventsCollector.ContainsRetryDelayWaiting().ShouldBeTrue();

        Task ending = trigger == "stop" ? consumer.StopAsync().AsTask() : consumer.Client.DisconnectAsync().AsTask();
        await ending.WaitAsync(TimeSpan.FromSeconds(10));

        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);

        if (trigger == "stop")
            await consumer.StartAsync();
        else
            await consumer.Client.ConnectAsync();

        // The message is consumed again without waiting for the delay to elapse. The client may still be reconnecting, and the helper
        // ignores the disconnected sessions
        await AsyncTestingUtil.WaitAsync(() => Volatile.Read(ref tryCount) == 2, TimeSpan.FromSeconds(10));
        await Helper.WaitUntilAllMessagesAreConsumedAsync(TimeSpan.FromSeconds(10));

        tryCount.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    // The endpoints share the channel, which is restarted
    [Fact]
    public async Task RetryPolicy_ShouldEndStreamOfOtherEndpoint()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TestingCollection<List<string?>> streams = [];
        TestingCollection<string?> receivedMessages = [];
        int canceledStreamsCount = 0;
        int tryCount = 0;

        await Host.ConfigureServicesAndRunAsync(services => services
            .AddLogging()
            .AddSilverback()
            .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
            .AddMqttClients(clients => clients
                .ConnectViaTcp("e2e-mqtt-broker")
                .AddClient(client => client
                    .WithClientId(DefaultClientId)
                    .Consume<TestEventOne>(endpoint => endpoint
                        .ConsumeFrom("e2e/stream")
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())
                    .Consume<TestEventTwo>(endpoint => endpoint
                        .ConsumeFrom("e2e/retry")
                        .WithAtLeastOnceQoS()
                        .OnError(policy => policy.Retry(1)))))
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleStreamAsync)
            .AddDelegateSubscriber<TestEventTwo>(HandleMessage));

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> stream)
        {
            List<string?> messages = [];
            streams.Add(messages);

            try
            {
                await foreach (TestEventOne message in stream)
                {
                    messages.Add(message.ContentEventOne);
                }
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceledStreamsCount);
            }
        }

        void HandleMessage(TestEventTwo message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("Retry!");

            receivedMessages.Add(message.ContentEventTwo);
        }

        IProducer streamProducer = Helper.GetProducerForEndpoint("e2e/stream");
        IProducer retryProducer = Helper.GetProducerForEndpoint("e2e/retry");
        await streamProducer.ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        await retryProducer.ProduceAsync(new TestEventTwo { ContentEventTwo = "2" });
        await streamProducer.ProduceAsync(new TestEventOne { ContentEventOne = "3" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        canceledStreamsCount.ShouldBe(1);
        streams.Count.ShouldBe(2);
        streams[0].ShouldBe(["1"]);
        streams[1].ShouldBe(["3"]);
        receivedMessages.ShouldBe(["2"]);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }

    [Fact]
    public async Task RetryPolicy_ShouldStopConsumer_WhenInterruptedStreamOfOtherEndpointFails()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        TestingCollection<string?> streamedMessages = [];
        int tryCount = 0;

        IStopConsumerErrorPolicyCallback callback = Substitute.For<IStopConsumerErrorPolicyCallback>();
        callback.OnStoppingConsumerAsync(Arg.Any<IInboundEnvelope>(), Arg.Any<Exception>()).Returns(Task.CompletedTask);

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
                        .ConsumeFrom("e2e/stream")
                        .WithAtLeastOnceQoS()
                        .AllowStreaming())
                    .Consume<TestEventTwo>(endpoint => endpoint
                        .ConsumeFrom("e2e/retry")
                        .WithAtLeastOnceQoS()
                        .OnError(policy => policy.Retry(1)))))
            .AddSingletonErrorPolicyCallback(callback)
            .AddDelegateSubscriber<IAsyncEnumerable<TestEventOne>>(HandleStreamAsync)
            .AddDelegateSubscriber<TestEventTwo>(HandleMessage));

        async Task HandleStreamAsync(IAsyncEnumerable<TestEventOne> stream)
        {
            try
            {
                await foreach (TestEventOne message in stream)
                {
                    streamedMessages.Add(message.ContentEventOne);
                }
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("Cleanup failed!");
            }
        }

        void HandleMessage(TestEventTwo message)
        {
            if (Interlocked.Increment(ref tryCount) == 1)
                throw new InvalidOperationException("Retry!");
        }

        MqttConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().OfType<MqttConsumer>().Single();
        await Helper.GetProducerForEndpoint("e2e/stream").ProduceAsync(new TestEventOne { ContentEventOne = "1" });
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        await Helper.GetProducerForEndpoint("e2e/retry").ProduceAsync(new TestEventTwo { ContentEventTwo = "2" });
        await AsyncTestingUtil.WaitAsync(() => consumer.Client.Status == ClientStatus.Disconnected, timeout);

        // The message being retried isn't consumed again until the consumer is started
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        streamedMessages.ShouldBe(["1"]);
        tryCount.ShouldBe(1);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(1);
        await callback.Received(1).OnStoppingConsumerAsync(
            Arg.Is<IInboundEnvelope>(envelope => envelope.Message is TestEventOne),
            Arg.Is<Exception>(exception => exception.Message == "Cleanup failed!"));

        await consumer.Client.ConnectAsync().AsTask().WaitAsync(timeout);
        await AsyncTestingUtil.WaitAsync(() => tryCount == 2, timeout);
        await Helper.WaitUntilAllMessagesAreConsumedAsync(timeout);

        tryCount.ShouldBe(2);
        DefaultClientSession.GetPendingMessagesCount().ShouldBe(0);
    }
}
