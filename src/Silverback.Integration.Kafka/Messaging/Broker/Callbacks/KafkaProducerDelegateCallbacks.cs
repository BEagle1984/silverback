// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using Silverback.Util;

namespace Silverback.Messaging.Broker.Callbacks;

internal static class KafkaProducerDelegateCallbacks
{
    public static IKafkaProducerCallback Log(Action<KafkaProducerLogCallbackContext> handler) =>
        new LogCallback(Check.NotNull(handler));

    public static IKafkaProducerCallback Statistics(Action<KafkaProducerStatisticsCallbackContext> handler) =>
        new StatisticsCallback(Check.NotNull(handler));

    private sealed class LogCallback : IKafkaProducerLogCallback
    {
        private readonly Action<KafkaProducerLogCallbackContext> _handler;

        public LogCallback(Action<KafkaProducerLogCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnProducerLog(KafkaProducerLogCallbackContext context) => _handler.Invoke(context);
    }

    private sealed class StatisticsCallback : IKafkaProducerStatisticsCallback
    {
        private readonly Action<KafkaProducerStatisticsCallbackContext> _handler;

        public StatisticsCallback(Action<KafkaProducerStatisticsCallbackContext> handler)
        {
            _handler = handler;
        }

        public void OnProducerStatistics(KafkaProducerStatisticsCallbackContext context) => _handler.Invoke(context);
    }
}
