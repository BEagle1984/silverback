// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Silverback.Messaging.Broker;
using Silverback.Messaging.HealthChecks;
using Silverback.Tests.Types;
using Xunit;

namespace Silverback.Tests.Integration.Messaging.HealthChecks;

public class ConsumersHealthCheckServiceTests
{
    private readonly FakeTimeProvider _timeProvider = new();

    private readonly IConsumer _stoppedConsumer;

    private readonly IConsumer _startedConsumer;

    private readonly IConsumer _connectedConsumer;

    private readonly IConsumer _consumingConsumer;

    public ConsumersHealthCheckServiceTests()
    {
        IConsumerStatusInfo? stoppedStatusInfo = Substitute.For<IConsumerStatusInfo>();
        stoppedStatusInfo.Status.Returns(ConsumerStatus.Stopped);
        stoppedStatusInfo.History.Returns([new ConsumerStatusChange(ConsumerStatus.Stopped, _timeProvider.GetUtcNow().UtcDateTime)]);
        _stoppedConsumer = Substitute.For<IConsumer>();
        _stoppedConsumer.Name.Returns("stopped");
        _stoppedConsumer.StatusInfo.Returns(stoppedStatusInfo);
        _stoppedConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic1")]);

        IConsumerStatusInfo? startedStatusInfo = Substitute.For<IConsumerStatusInfo>();
        startedStatusInfo.Status.Returns(ConsumerStatus.Started);
        startedStatusInfo.History.Returns([new ConsumerStatusChange(ConsumerStatus.Started, _timeProvider.GetUtcNow().UtcDateTime)]);
        _startedConsumer = Substitute.For<IConsumer>();
        _startedConsumer.Name.Returns("started");
        _startedConsumer.StatusInfo.Returns(startedStatusInfo);
        _startedConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic2")]);

        IConsumerStatusInfo? connectedStatusInfo = Substitute.For<IConsumerStatusInfo>();
        connectedStatusInfo.Status.Returns(ConsumerStatus.Connected);
        connectedStatusInfo.History.Returns([new ConsumerStatusChange(ConsumerStatus.Connected, _timeProvider.GetUtcNow().UtcDateTime)]);
        _connectedConsumer = Substitute.For<IConsumer>();
        _connectedConsumer.Name.Returns("connected");
        _connectedConsumer.StatusInfo.Returns(connectedStatusInfo);
        _connectedConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic3")]);

        IConsumerStatusInfo? consumingStatusInfo = Substitute.For<IConsumerStatusInfo>();
        consumingStatusInfo.Status.Returns(ConsumerStatus.Consuming);
        consumingStatusInfo.History.Returns([new ConsumerStatusChange(ConsumerStatus.Consuming, _timeProvider.GetUtcNow().UtcDateTime)]);
        _consumingConsumer = Substitute.For<IConsumer>();
        _consumingConsumer.Name.Returns("consuming");
        _consumingConsumer.StatusInfo.Returns(consumingStatusInfo);
        _consumingConsumer.EndpointsConfiguration.Returns([new TestConsumerEndpointConfiguration("topic4")]);
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldReturnEmptyCollection_WhenAllConsumersConnected()
    {
        ConsumerCollection consumerCollection = [_connectedConsumer, _consumingConsumer];
        IHostApplicationLifetime? hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();
        ConsumersHealthCheckService service = new(consumerCollection, hostApplicationLifetime, _timeProvider);

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.Zero);

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldReturnCollection_WhenSomeConsumersDisconnected()
    {
        ConsumerCollection consumerCollection = [_stoppedConsumer, _startedConsumer, _connectedConsumer, _consumingConsumer];
        IHostApplicationLifetime? hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();
        ConsumersHealthCheckService service = new(consumerCollection, hostApplicationLifetime, _timeProvider);

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.Zero);

        result.Count.ShouldBe(2);
        result.ShouldBe([_stoppedConsumer, _startedConsumer], true);
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldReturnEmptyCollection_WhenApplicationStopping()
    {
        ConsumerCollection consumerCollection = [_stoppedConsumer, _startedConsumer, _connectedConsumer, _consumingConsumer];
        IHostApplicationLifetime? hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();
        CancellationTokenSource applicationStoppingTokenSource = new();
        hostApplicationLifetime.ApplicationStopping.Returns(applicationStoppingTokenSource.Token);
        ConsumersHealthCheckService service = new(consumerCollection, hostApplicationLifetime, _timeProvider);

        applicationStoppingTokenSource.Cancel();

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.Zero);

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldReturnEmptyCollection_WhenGracePeriodNotElapsed()
    {
        ConsumerCollection consumerCollection = [_stoppedConsumer, _startedConsumer, _connectedConsumer, _consumingConsumer];
        IHostApplicationLifetime? hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();
        ConsumersHealthCheckService service = new(consumerCollection, hostApplicationLifetime, _timeProvider);

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.FromSeconds(10));

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldNotReturnConsumer_WhenLastStatusChangeHasNoTimestamp()
    {
        IConsumer consumerWithoutTimestamp = CreateStoppedConsumer("no-timestamp", null);
        IConsumer consumerStoppedLongAgo = CreateStoppedConsumer("stopped-long-ago", _timeProvider.GetUtcNow().UtcDateTime.AddHours(-1));
        ConsumerCollection consumerCollection = [consumerWithoutTimestamp, consumerStoppedLongAgo];
        ConsumersHealthCheckService service = new(consumerCollection, Substitute.For<IHostApplicationLifetime>(), _timeProvider);

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.FromMinutes(1));

        result.ShouldBe([consumerStoppedLongAgo]);
    }

    [Fact]
    public async Task GetDisconnectedConsumersAsync_ShouldReturnCollection_WhenGracePeriodElapsed()
    {
        ConsumerCollection consumerCollection = [_stoppedConsumer, _startedConsumer, _connectedConsumer, _consumingConsumer];
        IHostApplicationLifetime? hostApplicationLifetime = Substitute.For<IHostApplicationLifetime>();
        ConsumersHealthCheckService service = new(consumerCollection, hostApplicationLifetime, _timeProvider);

        IReadOnlyCollection<IConsumer> result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.FromMilliseconds(1000));

        result.ShouldBeEmpty();

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1000));

        result = await service.GetDisconnectedConsumersAsync(
            ConsumerStatus.Connected,
            TimeSpan.FromMilliseconds(1000));

        result.Count.ShouldBe(2);
        result.ShouldBe([_stoppedConsumer, _startedConsumer], true);
    }

    private static IConsumer CreateStoppedConsumer(string name, DateTime? lastStatusChangeTimestamp)
    {
        IConsumerStatusChange statusChange = Substitute.For<IConsumerStatusChange>();
        statusChange.Status.Returns(ConsumerStatus.Stopped);
        statusChange.Timestamp.Returns(lastStatusChangeTimestamp);

        IConsumerStatusInfo statusInfo = Substitute.For<IConsumerStatusInfo>();
        statusInfo.Status.Returns(ConsumerStatus.Stopped);
        statusInfo.History.Returns([statusChange]);

        IConsumer consumer = Substitute.For<IConsumer>();
        consumer.Name.Returns(name);
        consumer.StatusInfo.Returns(statusInfo);

        return consumer;
    }
}
