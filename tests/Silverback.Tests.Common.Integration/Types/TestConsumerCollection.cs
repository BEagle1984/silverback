// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Silverback.Messaging.Broker;

namespace Silverback.Tests.Types;

// Enumerates the consumers in the order they are added, unlike the ConsumerCollection
public sealed class TestConsumerCollection : IConsumerCollection
{
    private readonly List<IConsumer> _consumers = [];

    public int Count => _consumers.Count;

    public IConsumer this[string name] => _consumers.First(consumer => consumer.Name == name);

    public void Add(IConsumer consumer) => _consumers.Add(consumer);

    public IEnumerator<IConsumer> GetEnumerator() => _consumers.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
