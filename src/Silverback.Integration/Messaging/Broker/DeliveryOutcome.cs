// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Messaging.Broker;

/// <summary>
///     What happened to the deliveries of a transaction, according to the code that decides on their commit.
/// </summary>
internal enum DeliveryOutcome
{
    /// <summary>
    ///     The messages were processed. The deliveries are resolved.
    /// </summary>
    Committed,

    /// <summary>
    ///     The messages were discarded (e.g. filtered, unhandled or skipped by an error policy). The deliveries are resolved. The
    ///     ones that are certainly consumed again (e.g. because the consumer is stopping) are reported as <see cref="Released" /> instead,
    ///     except an MQTT batch or custom sequence.
    /// </summary>
    Skipped,

    /// <summary>
    ///     The messages are consumed again, to retry them, unless a seek moves past them.
    /// </summary>
    RolledBack,

    /// <summary>
    ///     The messages failed and stop the consumer. They are consumed again when it's restarted.
    /// </summary>
    Stopped,

    /// <summary>
    ///     The messages weren't processed because the incarnation is ending. They are consumed again, possibly by another consumer, unless a
    ///     seek moves past them.
    /// </summary>
    Released
}
