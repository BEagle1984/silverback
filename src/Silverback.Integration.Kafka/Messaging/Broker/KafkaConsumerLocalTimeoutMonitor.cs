// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Silverback.Messaging.Broker.Callbacks;
using Silverback.Util;

namespace Silverback.Messaging.Broker;

/// <summary>
///     Handles the consumer error callback and reverts the consumer <see cref="ConsumerStatus.Connected" /> status
///     to <see cref="ConsumerStatus.Started" /> when the local poll timeout is exceeded. The consumer should
///     eventually reconnect but this allows to accurately track its status.
/// </summary>
public class KafkaConsumerLocalTimeoutMonitor : IKafkaConsumerLogCallback
{
    /// <inheritdoc cref="IKafkaConsumerLogCallback.OnConsumerLog" />
    public void OnConsumerLog(KafkaConsumerLogCallbackContext context)
    {
        Check.NotNull(context);

        if (context.LogMessage.Facility != "MAXPOLL" || context.Consumer is not KafkaConsumer consumer)
            return;

        consumer.OnPollTimeout(context.LogMessage);
        context.Handled = true;
    }
}
