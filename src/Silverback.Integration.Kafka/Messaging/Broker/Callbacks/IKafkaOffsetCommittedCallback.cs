// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using Confluent.Kafka;

namespace Silverback.Messaging.Broker.Callbacks;

/// <summary>
///     Declares the <see cref="OnOffsetsCommitted" /> event handler.
/// </summary>
public interface IKafkaOffsetCommittedCallback : IBrokerClientCallback
{
    /// <summary>
    ///     Called to report the result of offset commits.
    /// </summary>
    /// <remarks>
    ///     The callback is invoked in the background, one call at a time per consumer. The results reported before a call begins, e.g. while
    ///     the previous one is running, are merged into it: the offsets of each partition are the last committed one and, if it failed since
    ///     then, the last failed one. Only the partitions that were part of the commits are included, and the callback isn't invoked if there
    ///     was nothing to commit.<br /><br />
    ///     The callback isn't part of the processing: a stop of the consumer that it requests waits for the messages in progress. The
    ///     client waits for the callback before completing the disconnection, so it must not wait for the client to connect, disconnect
    ///     or reconnect, nor for the consumer to start or to be caught up. The client might not be assigned the partitions anymore. An
    ///     exception is logged and has no other effect, except that the callbacks registered after this one aren't invoked for the same
    ///     commit.<br /><br />
    ///     When the application stops, the producers are disconnected at the same time as the consumers: a message produced by the callback
    ///     can fail then, and it's lost, since the offset is already committed and the callback isn't invoked again for it.<br /><br />
    ///     Possible error conditions:
    ///     <list type="bullet">
    ///         <item>
    ///             <description>
    ///                 Entire request or all partitions failed: <c>Error</c> is set to the value of the last failed partition, but
    ///                 each partition may have different errors.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 Some partitions failed: global <c>Error</c> is success
    ///                 (<see cref="Confluent.Kafka.ErrorCode.NoError" />).
    ///             </description>
    ///         </item>
    ///     </list>
    /// </remarks>
    /// <param name="offsets">
    ///     The per-partition offsets and success or error information and the overall operation success or error information.
    /// </param>
    /// <param name="consumer">
    ///     The related consumer instance.
    /// </param>
    void OnOffsetsCommitted(CommittedOffsets offsets, IKafkaConsumer consumer);
}
