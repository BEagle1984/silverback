// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal static class KafkaConsumerDelegateCallbacks
{
    public static IKafkaConsumerCallback PartitionsAssigned(Action<KafkaPartitionsAssignedCallbackContext> handler) =>
        new PartitionsAssignedCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback PartitionsRevoked(Action<KafkaPartitionsRevokedCallbackContext> handler) =>
        new PartitionsRevokedCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback OffsetsCommitted(Func<KafkaOffsetCommittedCallbackContext, Task> handler) =>
        new OffsetsCommittedCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback EndOfPartitionReached(Func<KafkaPartitionEofCallbackContext, Task> handler) =>
        new EndOfPartitionReachedCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback CaughtUp(Func<KafkaConsumerCaughtUpCallbackContext, Task> handler) =>
        new CaughtUpCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback ClientError(Action<KafkaConsumerErrorCallbackContext> handler) =>
        new ClientErrorCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback Log(Action<KafkaConsumerLogCallbackContext> handler) =>
        new LogCallback(Check.NotNull(handler));

    public static IKafkaConsumerCallback Statistics(Action<KafkaConsumerStatisticsCallbackContext> handler) =>
        new StatisticsCallback(Check.NotNull(handler));

    private sealed class PartitionsAssignedCallback : IKafkaPartitionsAssignedCallback
    {
        private readonly Action<KafkaPartitionsAssignedCallbackContext> _handler;

        public PartitionsAssignedCallback(Action<KafkaPartitionsAssignedCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnPartitionsAssigned(KafkaPartitionsAssignedCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class PartitionsRevokedCallback : IKafkaPartitionsRevokedCallback
    {
        private readonly Action<KafkaPartitionsRevokedCallbackContext> _handler;

        public PartitionsRevokedCallback(Action<KafkaPartitionsRevokedCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnPartitionsRevoked(KafkaPartitionsRevokedCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class OffsetsCommittedCallback : IKafkaOffsetCommittedCallback
    {
        private readonly Func<KafkaOffsetCommittedCallbackContext, Task> _handler;

        public OffsetsCommittedCallback(Func<KafkaOffsetCommittedCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnOffsetsCommittedAsync(KafkaOffsetCommittedCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class EndOfPartitionReachedCallback : IKafkaPartitionEofCallback
    {
        private readonly Func<KafkaPartitionEofCallbackContext, Task> _handler;

        public EndOfPartitionReachedCallback(Func<KafkaPartitionEofCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnEndOfTopicPartitionReachedAsync(KafkaPartitionEofCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class CaughtUpCallback : IKafkaConsumerCaughtUpCallback
    {
        private readonly Func<KafkaConsumerCaughtUpCallbackContext, Task> _handler;

        public CaughtUpCallback(Func<KafkaConsumerCaughtUpCallbackContext, Task> handler)
        {
            _handler = handler;
        }

        public Task OnConsumerCaughtUpAsync(KafkaConsumerCaughtUpCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class ClientErrorCallback : IKafkaConsumerErrorCallback
    {
        private readonly Action<KafkaConsumerErrorCallbackContext> _handler;

        public ClientErrorCallback(Action<KafkaConsumerErrorCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnConsumerError(KafkaConsumerErrorCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class LogCallback : IKafkaConsumerLogCallback
    {
        private readonly Action<KafkaConsumerLogCallbackContext> _handler;

        public LogCallback(Action<KafkaConsumerLogCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnConsumerLog(KafkaConsumerLogCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class StatisticsCallback : IKafkaConsumerStatisticsCallback
    {
        private readonly Action<KafkaConsumerStatisticsCallbackContext> _handler;

        public StatisticsCallback(Action<KafkaConsumerStatisticsCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnConsumerStatistics(KafkaConsumerStatisticsCallbackContext context) => _handler.Invoke(context);
    }
}
