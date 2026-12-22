// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

namespace Silverback.Tests.Integration.E2E.TestTypes;

// The calls that stop, start, disconnect or reconnect a consumer
public enum LifecycleCall
{
    Stop,

    StopWithoutWaiting,

    StopAndStart,

    Disconnect,

    Reconnect,

    TriggerReconnect
}
