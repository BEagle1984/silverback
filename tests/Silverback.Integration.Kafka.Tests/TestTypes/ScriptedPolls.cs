// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.Threading;
using Confluent.Kafka;

namespace Silverback.Tests.Integration.Kafka.TestTypes;

// The results that a substituted native client returns, one per call. A BlockingCollection isn't suitable: its wait begins with a spin
// that yields to the other threads without checking the timeout, turning a poll of a few milliseconds into seconds on a busy machine.
public sealed class ScriptedPolls : IDisposable
{
    private readonly ConcurrentQueue<Func<ConsumeResult<byte[]?, byte[]?>?>> _polls = new();

    private readonly Semaphore _availablePolls = new(0, int.MaxValue);

    public void Add(Func<ConsumeResult<byte[]?, byte[]?>?> poll)
    {
        _polls.Enqueue(poll);
        _availablePolls.Release();
    }

    // Returns null if the timeout elapses before a poll is added
    public ConsumeResult<byte[]?, byte[]?>? Consume(TimeSpan timeout) =>
        _availablePolls.WaitOne(timeout) && _polls.TryDequeue(out Func<ConsumeResult<byte[]?, byte[]?>?>? poll) ? poll.Invoke() : null;

    public void Dispose() => _availablePolls.Dispose();
}
