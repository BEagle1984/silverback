// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Buffers;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Silverback.Configuration;
using Silverback.Messaging.Broker;
using Silverback.Messaging.Broker.Mqtt;
using Silverback.Messaging.Broker.Mqtt.Mocks;
using Silverback.Messaging.Configuration;
using Silverback.Messaging.Consuming.ErrorHandling;
using Silverback.Messaging.Messages;
using Silverback.Messaging.Publishing;
using Silverback.Testing;
using Silverback.Tests.Integration.E2E.TestHost;
using Silverback.Tests.Integration.E2E.TestTypes;
using Silverback.Tests.Integration.E2E.TestTypes.Messages;
using Xunit;

namespace Silverback.Tests.Integration.E2E;

[Trait("Type", "E2E")]
[Trait("Broker", "Kafka")]
[Trait("Broker", "MQTT")]
public class BrokerClientsShutdownTests : E2ETests
{
    public BrokerClientsShutdownTests(ITestOutputHelper testOutputHelper)
        : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    public async Task StopAsync_ShouldAllowInFlightSubscriberToPublishBeforeDisconnectingClients(
        bool consumeMqtt,
        bool produceMqtt,
        bool shareMqttClient,
        bool batchProcessing)
    {
        const string inputTopic = "shutdown-input";
        const string outputTopic = "shutdown-output";
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> published = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverback = services.AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(kafka => kafka.WithDefaultPartitionsCount(1))
                    .AddMockedMqtt());

            silverback.AddKafkaClients(clients =>
            {
                clients.WithBootstrapServers("PLAINTEXT://e2e");

                if (!consumeMqtt)
                {
                    clients.AddConsumer(consumer => consumer
                        .WithGroupId("shutdown-group")
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint.ConsumeFrom(inputTopic);

                            if (batchProcessing)
                                endpoint.EnableBatchProcessing(1);
                        }));
                }

                if (!produceMqtt)
                {
                    clients.AddProducer(producer => producer
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(outputTopic)));
                }
            });

            silverback.AddMqttClients(clients =>
            {
                clients.ConnectViaTcp("e2e-mqtt-broker");

                if (consumeMqtt)
                {
                    clients.AddClient(client =>
                    {
                        client.WithClientId("shutdown-consumer")
                            .Consume<TestEventOne>(endpoint =>
                            {
                                endpoint.ConsumeFrom(inputTopic);

                                if (batchProcessing)
                                    endpoint.EnableBatchProcessing(1);
                            });

                        if (shareMqttClient)
                            client.Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(outputTopic));
                    });
                }

                if (produceMqtt && !shareMqttClient)
                {
                    clients.AddClient(client => client
                        .WithClientId("shutdown-producer")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo(outputTopic)));
                }
            });

            if (batchProcessing)
            {
                silverback.AddDelegateSubscriber<IMessageStreamEnumerable<TestEventOne>, IPublisher, CancellationToken>(async Task (batch, publisher, cancellationToken) =>
                {
                    TestEventOne? receivedMessage = null;

                    await foreach (TestEventOne message in batch)
                    {
                        receivedMessage = message;
                    }

                    await HandleEventAsync(receivedMessage!, publisher, cancellationToken);
                });
            }
            else
            {
                silverback.AddDelegateSubscriber<TestEventOne, IPublisher, CancellationToken>(HandleEventAsync);
            }
        });

        async Task HandleEventAsync(TestEventOne message, IPublisher publisher, CancellationToken cancellationToken)
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(() => stopping.TrySetResult(true));
            started.TrySetResult(true);
            await release.Task.WaitAsync(timeout, CancellationToken.None);

            await publisher.PublishAsync(new TestEventTwo { ContentEventTwo = message.ContentEventOne }, cancellationToken: CancellationToken.None);
            published.TrySetResult(true);
        }

        IKafkaTestingHelper kafka = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        IMqttTestingHelper mqtt = Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>();
        ITestingHelper inputHelper = consumeMqtt ? mqtt : kafka;
        IHost application = Host.ServiceProvider.GetRequiredService<IHost>();
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        Producer producer = (Producer)Host.ServiceProvider.GetRequiredService<IProducerCollection>().Single();
        Task? shutdown = null;

        try
        {
            ReferenceEquals(consumer.Client, producer.Client).ShouldBe(shareMqttClient);

            await inputHelper.GetProducerForEndpoint(inputTopic)
                .ProduceAsync(new TestEventOne { ContentEventOne = "published-during-shutdown" });
            await started.Task.WaitAsync(timeout);

            shutdown = application.StopAsync();
            await stopping.Task.WaitAsync(timeout);

            shutdown.IsCompleted.ShouldBeFalse();
            consumer.Client.Status.ShouldBe(ClientStatus.Initialized);
            producer.Client.Status.ShouldBe(ClientStatus.Initialized);

            release.TrySetResult(true);
            await published.Task.WaitAsync(timeout);
            await shutdown.WaitAsync(timeout);

            byte[] output = produceMqtt
                ? mqtt.GetMessages(outputTopic).ShouldHaveSingleItem().Payload.ToArray()
                : kafka.GetTopic(outputTopic).GetAllMessages().ShouldHaveSingleItem().Value!;
            JsonSerializer.Deserialize<TestEventTwo>(output)!.ContentEventTwo.ShouldBe("published-during-shutdown");

            consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
            producer.Client.Status.ShouldBe(ClientStatus.Disconnected);
        }
        finally
        {
            release.TrySetResult(true);

            if (shutdown != null)
                await shutdown.WaitAsync(timeout);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StopAsync_ShouldRollBackWithoutApplyingErrorPolicies_WhenShutdownCancelsProcessing(bool consumeMqtt, bool batchProcessing)
    {
        const string inputTopic = "shutdown-input";
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISkipMessageErrorPolicyCallback callback = Substitute.For<ISkipMessageErrorPolicyCallback, IStopConsumerErrorPolicyCallback>();

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            SilverbackBuilder silverback = services.AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(kafka => kafka.WithDefaultPartitionsCount(1))
                    .AddMockedMqtt())
                .AddSingletonErrorPolicyCallback(callback);

            if (consumeMqtt)
            {
                silverback.AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId("shutdown-consumer")
                        .Consume<TestEventOne>(endpoint =>
                        {
                            // QoS 1, since a QoS 0 delivery is lost on disconnect and is no longer pending, even if not acknowledged
                            endpoint.ConsumeFrom(inputTopic).WithAtLeastOnceQoS().OnError(policy => policy.Skip());

                            if (batchProcessing)
                                endpoint.EnableBatchProcessing(1);
                        })));
            }
            else
            {
                silverback.AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId("shutdown-group")
                        .DisableAutoCommit()
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint.ConsumeFrom(inputTopic).OnError(policy => policy.Skip());

                            if (batchProcessing)
                                endpoint.EnableBatchProcessing(1);
                        })));
            }

            if (batchProcessing)
                silverback.AddDelegateSubscriber<IMessageStreamEnumerable<TestEventOne>, CancellationToken>(HandleBatchAsync);
            else
                silverback.AddDelegateSubscriber<TestEventOne, CancellationToken>(HandleEventAsync);
        });

        async Task HandleBatchAsync(IMessageStreamEnumerable<TestEventOne> batch, CancellationToken cancellationToken)
        {
            TestEventOne? receivedMessage = null;

            await foreach (TestEventOne message in batch)
            {
                receivedMessage = message;
            }

            // Process the complete batch, which the skip policy would commit
            await HandleEventAsync(receivedMessage!, cancellationToken);
        }

        async Task HandleEventAsync(TestEventOne message, CancellationToken cancellationToken)
        {
            started.TrySetResult(true);

            // Canceled by the shutdown
            await Task.Delay(timeout, cancellationToken);
        }

        IKafkaTestingHelper kafka = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        IMqttTestingHelper mqtt = Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>();
        ITestingHelper inputHelper = consumeMqtt ? mqtt : kafka;
        IHost application = Host.ServiceProvider.GetRequiredService<IHost>();
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await inputHelper.GetProducerForEndpoint(inputTopic).ProduceAsync(new TestEventOne { ContentEventOne = "canceled-by-shutdown" });
        await started.Task.WaitAsync(timeout);
        IClientSession? mqttSession = consumeMqtt ? mqtt.GetClientSession("shutdown-consumer") : null;

        await application.StopAsync().WaitAsync(timeout);

        // Neither skipped nor committed, to be consumed again
        callback.ReceivedCalls().ShouldBeEmpty();
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);

        if (consumeMqtt)
            mqttSession.ShouldNotBeNull().GetPendingMessagesCount().ShouldBe(1);
        else
            kafka.GetConsumerGroup("shutdown-group").GetCommittedOffsetsCount(inputTopic).ShouldBe(0);
    }

    [Fact]
    public async Task HostStopAsync_ShouldNotWaitForPublishOfOtherClient_WhenConnectionsAreLost()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception?> publishResult = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            services.AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId("shutdown-consumer")
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("shutdown-input")))
                    .AddClient(client => client
                        .WithClientId("shutdown-producer")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("shutdown-output"))))
                .AddDelegateSubscriber<TestEventOne, IPublisher, CancellationToken>(HandleEventAsync);
            services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
        });

        async Task HandleEventAsync(TestEventOne message, IPublisher publisher, CancellationToken cancellationToken)
        {
            await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());
            started.TrySetResult();
            await canceled.Task.WaitAsync(timeout, CancellationToken.None);

            // Waits for the connection of the other client, until it's disconnected
            Exception? exception = await Record.ExceptionAsync(async () =>
                await publisher.PublishAsync(new TestEventTwo(), cancellationToken: CancellationToken.None));
            publishResult.TrySetResult(exception);
        }

        RecordingMqttNetClientFactory clientFactory =
            (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();
        IHost application = Host.ServiceProvider.GetRequiredService<IHost>();
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();

        await Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>().GetProducerForEndpoint("shutdown-input")
            .ProduceAsync(new TestEventOne());
        await started.Task.WaitAsync(timeout);

        // The processing is canceled when the consumer notices the lost connection
        await clientFactory.MakeBrokerUnavailableAsync("shutdown-producer");
        clientFactory.LoseConnection("shutdown-consumer");
        await canceled.Task.WaitAsync(timeout);

        try
        {
            await application.StopAsync().WaitAsync(timeout);
        }
        finally
        {
            clientFactory.IsBrokerUnavailable = false;
        }

        (await publishResult.Task.WaitAsync(timeout)).ShouldNotBeNull();
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
        consumer.Client.Status.ShouldBe(ClientStatus.Disconnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_ShouldLetMessageBeConsumedAgain_WhenPublishIsCanceledWhileMqttBrokerIsUnavailable(bool skipFailedMessages)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            services.AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options
                    .AddMockedKafka(kafka => kafka.WithDefaultPartitionsCount(1))
                    .AddMockedMqtt())
                .AddKafkaClients(clients => clients
                    .WithBootstrapServers("PLAINTEXT://e2e")
                    .AddConsumer(consumer => consumer
                        .WithGroupId("shutdown-group")
                        .CommitOffsetEach(1)
                        .Consume<TestEventOne>(endpoint =>
                        {
                            endpoint.ConsumeFrom("shutdown-input");

                            if (skipFailedMessages)
                                endpoint.OnError(policy => policy.Skip());
                        })))
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId("shutdown-producer")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("shutdown-output"))))
                .AddDelegateSubscriber<TestEventOne, IPublisher, CancellationToken>(HandleEventAsync);
            services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
        });

        async Task HandleEventAsync(TestEventOne message, IPublisher publisher, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref attempts);
            Task publishing = publisher.PublishAsync(new TestEventTwo { ContentEventTwo = message.ContentEventOne }, cancellationToken);

            // The message is queued already
            started.TrySetResult();
            await publishing;
        }

        RecordingMqttNetClientFactory clientFactory =
            (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();
        IKafkaTestingHelper kafkaHelper = Host.ServiceProvider.GetRequiredService<IKafkaTestingHelper>();
        IMqttTestingHelper mqttHelper = Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>();
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await clientFactory.MakeBrokerUnavailableAsync("shutdown-producer");
        await kafkaHelper.GetProducerForEndpoint("shutdown-input").ProduceAsync(new TestEventOne { ContentEventOne = "message" });
        await started.Task.WaitAsync(timeout);

        try
        {
            await consumer.StopAsync().AsTask().WaitAsync(timeout);
        }
        finally
        {
            clientFactory.IsBrokerUnavailable = false;
        }

        kafkaHelper.GetConsumerGroup("shutdown-group").GetCommittedOffsetsCount("shutdown-input").ShouldBe(0);

        await consumer.StartAsync();
        await AsyncTestingUtil.WaitAsync(
            () => kafkaHelper.GetConsumerGroup("shutdown-group").GetCommittedOffsetsCount("shutdown-input") == 1,
            timeout);
        attempts.ShouldBe(2);

        // The first one was still queued
        mqttHelper.GetMessages("shutdown-output").Count.ShouldBe(2);
    }

    [Fact]
    public async Task StopAsync_ShouldWaitForPublishOfOtherClient_WhenConnectionsAreLost()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Exception?> publishResult = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await Host.ConfigureServicesAndRunAsync(services =>
        {
            services.AddLogging()
                .AddSilverback()
                .WithConnectionToMessageBroker(options => options.AddMockedMqtt())
                .AddMqttClients(clients => clients
                    .ConnectViaTcp("e2e-mqtt-broker")
                    .AddClient(client => client
                        .WithClientId("shutdown-consumer")
                        .Consume<TestEventOne>(endpoint => endpoint.ConsumeFrom("shutdown-input")))
                    .AddClient(client => client
                        .WithClientId("shutdown-producer")
                        .Produce<TestEventTwo>(endpoint => endpoint.ProduceTo("shutdown-output"))))
                .AddDelegateSubscriber<TestEventOne, IPublisher, CancellationToken>(HandleEventAsync);
            services.AddSingleton<IMqttNetClientFactory, RecordingMqttNetClientFactory>();
        });

        async Task HandleEventAsync(TestEventOne message, IPublisher publisher, CancellationToken cancellationToken)
        {
            await using CancellationTokenRegistration registration = cancellationToken.Register(() => canceled.TrySetResult());
            started.TrySetResult();
            await canceled.Task.WaitAsync(timeout, CancellationToken.None);
            Exception? exception = await Record.ExceptionAsync(async () =>
                await publisher.PublishAsync(new TestEventTwo(), cancellationToken: CancellationToken.None));
            publishResult.TrySetResult(exception);
        }

        RecordingMqttNetClientFactory clientFactory =
            (RecordingMqttNetClientFactory)Host.ServiceProvider.GetRequiredService<IMqttNetClientFactory>();
        IMqttTestingHelper helper = Host.ServiceProvider.GetRequiredService<IMqttTestingHelper>();
        IConsumer consumer = Host.ServiceProvider.GetRequiredService<IConsumerCollection>().Single();
        await helper.GetProducerForEndpoint("shutdown-input").ProduceAsync(new TestEventOne());
        await started.Task.WaitAsync(timeout);

        await clientFactory.MakeBrokerUnavailableAsync("shutdown-producer");
        clientFactory.LoseConnection("shutdown-consumer");
        await canceled.Task.WaitAsync(timeout);
        Task stopping = consumer.StopAsync().AsTask();
        await Task.Delay(300);
        stopping.IsCompleted.ShouldBeFalse();

        clientFactory.IsBrokerUnavailable = false;
        await stopping.WaitAsync(timeout);

        publishResult.Task.IsCompleted.ShouldBeTrue();
        (await publishResult.Task).ShouldBeNull();
        helper.GetMessages("shutdown-output").Count.ShouldBe(1);
        consumer.StatusInfo.Status.ShouldBe(ConsumerStatus.Stopped);
    }
}
