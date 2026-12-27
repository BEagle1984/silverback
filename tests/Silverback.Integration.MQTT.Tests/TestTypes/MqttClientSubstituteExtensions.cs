// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Threading.Tasks;
using MQTTnet;
using NSubstitute;

namespace Silverback.Tests.Integration.Mqtt.TestTypes;

public static class MqttClientSubstituteExtensions
{
    // Returns the function that raises the event, to be awaited by the substituted ConnectAsync before it connects, like MQTTnet does. It must
    // be called before the client is wrapped.
    public static Func<Task> CaptureConnectingEvent(this IMqttClient nativeClient)
    {
        Func<MqttClientConnectingEventArgs, Task>? connectingHandler = null;
        nativeClient.When(client => client.ConnectingAsync += Arg.Any<Func<MqttClientConnectingEventArgs, Task>>())
            .Do(call => connectingHandler = call.Arg<Func<MqttClientConnectingEventArgs, Task>>());

        return () => connectingHandler?.Invoke(new MqttClientConnectingEventArgs(new MqttClientOptions())) ?? Task.CompletedTask;
    }
}
