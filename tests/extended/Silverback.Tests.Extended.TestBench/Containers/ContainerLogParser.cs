// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Silverback.Tests.Extended.TestBench.Producer;
using Silverback.Tests.Extended.TestBench.Utils;
using Silverback.Tests.Extended.TestBench.ViewModel;
using Silverback.Tests.Extended.TestBench.ViewModel.Containers;
using Silverback.Tests.Extended.TestBench.ViewModel.Logs;
using Silverback.Tests.Extended.TestBench.ViewModel.Topics;

namespace Silverback.Tests.Extended.TestBench.Containers;

public sealed partial class ContainerLogParser : IDisposable
{
    private readonly ContainerInstanceViewModel _container;

    private readonly MainViewModel _mainViewModel;

    private readonly MessagesTracker _messagesTracker;

    private readonly ILogger<ContainerLogParser> _logger;

    private readonly CancellationTokenSource _stoppingTokenSource = new();

    [SuppressMessage("Usage", "VSTHRD110:Observe result of async calls", Justification = "Fire and forget")]
    public ContainerLogParser(
        ContainerInstanceViewModel containerInstance,
        MainViewModel mainViewModel,
        MessagesTracker messagesTracker,
        ILogger<ContainerLogParser> logger)
    {
        _container = containerInstance;
        _mainViewModel = mainViewModel;
        _messagesTracker = messagesTracker;
        _logger = logger;

        Task.Run(() => TailLogAsync(_stoppingTokenSource.Token));
    }

    public void Dispose()
    {
        _stoppingTokenSource.Cancel();
        _stoppingTokenSource.Dispose();
    }

    [GeneratedRegex(@"^(?<timestamp>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<logLevel>[A-Z]+)\] (?<message>.+)$")]
    private static partial Regex LogLineRegex();

    [GeneratedRegex(@"Application started\.")]
    private static partial Regex ApplicationStartedRegex();

    [GeneratedRegex(@"Application is shutting down\.\.\.")]
    private static partial Regex ApplicationShuttingDownRegex();

    [GeneratedRegex(@"^Processing consumed message \| EndpointName: (?<topicName>[^,]+), BrokerMessageId: ")]
    private static partial Regex MessageConsumedRegex();

    [GeneratedRegex(@"^Processing message (?<messageId>\S+) from topic (?<topicName>\S+)")]
    private static partial Regex MessageProcessingRegex();

    [GeneratedRegex(@"^Simulated failure processing message (?<messageId>\S+) from topic (?<topicName>\S+)")]
    private static partial Regex MessageProcessingErrorRegex();

    [GeneratedRegex(@"Successfully processed message (?<messageId>[^']+) from topic (?<topicName>[^\s]+)")]
    private static partial Regex MessageProcessedRegex();

    [GeneratedRegex(@"Message (?<messageId>[^']+) from topic (?<topicName>[^\s]+) skipped via error policy")]
    private static partial Regex MessageSkippedRegex();

    [GeneratedRegex(@"Assigned partition (?<topicName>.+)\[(?<partition>\d+)\]")]
    private static partial Regex PartitionAssignedRegex();

    [GeneratedRegex(@"Revoked partition (?<topicName>.+)\[(?<partition>\d+)\]")]
    private static partial Regex PartitionRevokedRegex();

    [GeneratedRegex(@"Lost partition (?<topicName>.+)\[(?<partition>\d+)\]")]
    private static partial Regex PartitionLostRegex();

    [GeneratedRegex(@"Consumer subscribed to (?<topicName>.+?) \| ")]
    private static partial Regex TopicSubscribedRegex();

    [GeneratedRegex(@"All clients disconnected")]
    private static partial Regex AllClientsDisconnectedRegex();

    [GeneratedRegex(@"^\$share/[^/]+/")]
    private static partial Regex SharedSubscriptionPrefixRegex();

    private static async Task WaitFileExistsAsync(string logPath)
    {
        while (!File.Exists(logPath))
        {
            await Task.Delay(500);
        }
    }

    private async Task TailLogAsync(CancellationToken stoppingToken)
    {
        string logPath = Path.Combine(FileSystemHelper.LogsFolder, $"{_container.Name}.log");

        try
        {
            await WaitFileExistsAsync(logPath);
            await TailLogAsync(logPath, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Ignore
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Error while tailing the log file {LogPath}", logPath);
        }
    }

    private async Task TailLogAsync(string logPath, CancellationToken stoppingToken)
    {
        await using FileStream fileStream = new(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(fileStream);

        while (!stoppingToken.IsCancellationRequested)
        {
            string? line;
            while ((line = await reader.ReadLineAsync(stoppingToken)) != null)
            {
                ParseLogLine(line);
            }

            await Task.Delay(500, stoppingToken);
        }
    }

    private void ParseLogLine(string? logLine)
    {
        if (logLine == null)
            return;

        Match match = LogLineRegex().Match(logLine);

        if (!match.Success)
            return;

        string logLevel = match.Groups["logLevel"].Value;
        string message = match.Groups["message"].Value;
        DateTime timestamp = DateTime.ParseExact(match.Groups["timestamp"].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

        switch (logLevel)
        {
            case "WRN":
                _container.Statistics.IncrementWarningsCount();
                _mainViewModel.Logs.AddWarning(timestamp, message, _container);
                MatchPartitionLost(message, timestamp);
                break;
            case "ERR":
                _container.Statistics.IncrementErrorsCount();
                _mainViewModel.Logs.AddError(timestamp, message, _container);
                break;
            case "FTL":
                _container.Statistics.IncrementFatalErrorsCount();
                _mainViewModel.Logs.AddFatal(timestamp, message, _container);
                break;
            case "INF":
                ParseInfoMessage(message, timestamp);
                break;
            case "VRB":
                ParseVerboseMessage(message, timestamp);
                break;
        }
    }

    private void ParseInfoMessage(string message, DateTime timestamp)
    {
        if (MatchConsumed(message))
            return;

        if (MatchProcessing(message, timestamp))
            return;

        if (MatchProcessingError(message, timestamp))
            return;

        if (MatchProcessed(message, timestamp))
            return;

        if (MatchSkipped(message, timestamp))
            return;

        if (MatchStarted(message, timestamp))
            return;

        if (MatchPartitionAssigned(message, timestamp))
            return;

        if (MatchPartitionRevoked(message, timestamp))
            return;

        if (MatchTopicSubscribed(message, timestamp))
            return;

        MatchStopped(message, timestamp);
    }

    private void ParseVerboseMessage(string message, DateTime timestamp) =>
        MatchAllClientsDisconnected(message, timestamp);

    private bool MatchConsumed(string message)
    {
        Match match = MessageConsumedRegex().Match(message);

        if (!match.Success)
            return false;

        _container.Statistics.IncrementConsumedMessagesCount();
        _messagesTracker.TrackConsumed(match.Groups["topicName"].Value);

        return true;
    }

    private bool MatchProcessing(string message, DateTime timestamp)
    {
        Match match = MessageProcessingRegex().Match(message);

        if (!match.Success)
            return false;

        // Finished messages are not reopened by a late or duplicate delivery
        if (_messagesTracker.IsPending(match.Groups["messageId"].Value) &&
            _mainViewModel.TryGetTopic(match.Groups["topicName"].Value, out TopicViewModel? topicViewModel))
        {
            _mainViewModel.Trace.TraceProcessing(
                match.Groups["messageId"].Value,
                topicViewModel,
                new LogEntry(timestamp, message, _container));
        }

        return true;
    }

    private bool MatchProcessingError(string message, DateTime timestamp)
    {
        Match match = MessageProcessingErrorRegex().Match(message);

        if (!match.Success)
            return false;

        // Finished messages are not reopened by a late or duplicate delivery
        if (_messagesTracker.IsPending(match.Groups["messageId"].Value) &&
            _mainViewModel.TryGetTopic(match.Groups["topicName"].Value, out TopicViewModel? topicViewModel))
        {
            _mainViewModel.Trace.TraceProcessingError(
                match.Groups["messageId"].Value,
                topicViewModel,
                new LogEntry(timestamp, message, _container));
        }

        return true;
    }

    private bool MatchProcessed(string message, DateTime timestamp)
    {
        Match match = MessageProcessedRegex().Match(message);
        if (!match.Success)
            return false;

        _container.Statistics.IncrementProcessedMessagesCount();
        TopicViewModel? topicViewModel = _messagesTracker.TrackProcessed(match.Groups["topicName"].Value, match.Groups["messageId"].Value);

        if (topicViewModel != null)
        {
            _mainViewModel.Trace.TraceProcessed(
                match.Groups["messageId"].Value,
                topicViewModel,
                new LogEntry(timestamp, message, _container));
        }

        return true;
    }

    private bool MatchSkipped(string message, DateTime timestamp)
    {
        Match match = MessageSkippedRegex().Match(message);
        if (!match.Success)
            return false;

        _container.Statistics.IncrementProcessedMessagesCount();
        TopicViewModel? topicViewModel = _messagesTracker.TrackProcessed(match.Groups["topicName"].Value, match.Groups["messageId"].Value);

        if (topicViewModel != null)
        {
            _mainViewModel.Trace.TraceProcessed(
                match.Groups["messageId"].Value,
                topicViewModel,
                new LogEntry(timestamp, message, _container));
        }

        return true;
    }

    private bool MatchStarted(string message, DateTime timestamp)
    {
        if (_container.Started.HasValue)
            return false;

        Match match = ApplicationStartedRegex().Match(message);

        if (!match.Success)
            return false;

        _container.SetStarted(timestamp);
        return true;
    }

    [SuppressMessage("Usage", "VSTHRD110:Observe result of async calls", Justification = "Fire and forget")]
    private void MatchStopped(string message, DateTime timestamp)
    {
        if (_container.Stopped.HasValue)
            return;

        Match match = ApplicationShuttingDownRegex().Match(message);

        if (!match.Success)
            return;

        _container.SetStopped(timestamp);

        _mainViewModel.Logs.AddInformation(timestamp, "Shutdown initiated", _container);

        // Delayed dispose to allow the log parser to finish processing the last messages
        Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(5), _stoppingTokenSource.Token);
            Dispose();
        });
    }

    private bool MatchPartitionAssigned(string message, DateTime timestamp)
    {
        Match match = PartitionAssignedRegex().Match(message);

        if (!match.Success)
            return false;

        TopicPartition topicPartition = new(match.Groups["topicName"].Value, int.Parse(match.Groups["partition"].Value, CultureInfo.InvariantCulture));
        Application.Current.Dispatcher.Invoke(() => _container.AssignedKafkaPartitions.Add(topicPartition));

        if (_mainViewModel.TryGetTopic(topicPartition.Topic, out TopicViewModel? topicViewModel) &&
            topicViewModel is KafkaTopicViewModel kafkaTopicViewModel)
        {
            kafkaTopicViewModel.TrackPartitionAssigned(timestamp, topicPartition.Partition, _container);
        }

        _mainViewModel.Logs.AddInformation(timestamp, message, _container);

        return true;
    }

    private bool MatchPartitionRevoked(string message, DateTime timestamp)
    {
        Match match = PartitionRevokedRegex().Match(message);

        if (!match.Success)
            return false;

        TrackReleasedPartition(match, timestamp);
        _mainViewModel.Logs.AddInformation(timestamp, message, _container);

        return true;
    }

    private void MatchPartitionLost(string message, DateTime timestamp)
    {
        Match match = PartitionLostRegex().Match(message);

        if (match.Success)
            TrackReleasedPartition(match, timestamp);
    }

    private void TrackReleasedPartition(Match match, DateTime timestamp)
    {
        TopicPartition topicPartition = new(match.Groups["topicName"].Value, int.Parse(match.Groups["partition"].Value, CultureInfo.InvariantCulture));
        Application.Current.Dispatcher.Invoke(() => _container.AssignedKafkaPartitions.Remove(topicPartition));

        if (_mainViewModel.TryGetTopic(topicPartition.Topic, out TopicViewModel? topicViewModel) &&
            topicViewModel is KafkaTopicViewModel kafkaTopicViewModel)
        {
            kafkaTopicViewModel.TrackPartitionRevoked(timestamp, topicPartition.Partition, _container);
        }
    }

    private bool MatchTopicSubscribed(string message, DateTime timestamp)
    {
        Match match = TopicSubscribedRegex().Match(message);

        if (!match.Success)
            return false;

        string topicName = match.Groups["topicName"].Value;
        Application.Current.Dispatcher.Invoke(() => _container.SubscribedMqttTopics.Add(topicName));

        topicName = SharedSubscriptionPrefixRegex().Replace(topicName, "");

        if (_mainViewModel.TryGetTopic(topicName, out TopicViewModel? topicViewModel) &&
            topicViewModel is MqttTopicViewModel mqttTopicViewModel)
        {
            mqttTopicViewModel.TrackSubscribed(timestamp, _container);
        }

        _mainViewModel.Logs.AddInformation(timestamp, message, _container);

        return true;
    }

    private void MatchAllClientsDisconnected(string message, DateTime timestamp)
    {
        Match match = AllClientsDisconnectedRegex().Match(message);

        if (!match.Success)
            return;

        _mainViewModel.Logs.AddInformation(timestamp, message, _container);

        foreach (string topicFilter in _container.SubscribedMqttTopics)
        {
            string topicName = SharedSubscriptionPrefixRegex().Replace(topicFilter, "");

            if (_mainViewModel.TryGetTopic(topicName, out TopicViewModel? topicViewModel) &&
                topicViewModel is MqttTopicViewModel mqttTopicViewModel)
            {
                mqttTopicViewModel.TrackUnsubscribed(timestamp, _container);
            }
        }
    }
}
