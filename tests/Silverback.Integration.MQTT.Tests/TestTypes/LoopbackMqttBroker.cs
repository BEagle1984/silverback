// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Silverback.Tests.Integration.Mqtt.TestTypes;

// A minimal broker listening on the loopback interface, which lets a real MQTTnet client connect: it accepts every CONNECT with a
// successful CONNACK, answers the PINGREQ and ignores any other packet
public sealed class LoopbackMqttBroker : IAsyncDisposable
{
    private const int ConnectPacketType = 1;

    private const int PingRequestPacketType = 12;

    private const int DisconnectPacketType = 14;

    private const byte Mqtt5ProtocolLevel = 5;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    private readonly CancellationTokenSource _cancellationTokenSource = new();

    private readonly ConcurrentBag<Task> _connectionTasks = [];

    private readonly Task _acceptTask;

    public LoopbackMqttBroker()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(AcceptConnectionsAsync);
    }

    public int Port { get; }

    public async ValueTask DisposeAsync()
    {
        await _cancellationTokenSource.CancelAsync();
        await _acceptTask;
        await Task.WhenAll(_connectionTasks);

        _listener.Dispose();
        _cancellationTokenSource.Dispose();
    }

    private static async Task<int> ReadRemainingLengthAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1];
        int remainingLength = 0;
        int shift = 0;

        // Variable byte integer: 7 bits per byte, with the most significant bit set when another byte follows
        do
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken);
            remainingLength |= (buffer[0] & 0x7F) << shift;
            shift += 7;
        }
        while ((buffer[0] & 0x80) != 0);

        return remainingLength;
    }

    private async Task AcceptConnectionsAsync()
    {
        try
        {
            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cancellationTokenSource.Token);
                _connectionTasks.Add(Task.Run(() => HandleConnectionAsync(client)));
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using TcpClient disposableClient = client;
        CancellationToken cancellationToken = _cancellationTokenSource.Token;
        NetworkStream stream = client.GetStream();
        byte[] fixedHeader = new byte[1];

        try
        {
            while (await stream.ReadAsync(fixedHeader, cancellationToken) > 0)
            {
                byte[] body = new byte[await ReadRemainingLengthAsync(stream, cancellationToken)];
                await stream.ReadExactlyAsync(body, cancellationToken);

                switch (fixedHeader[0] >> 4)
                {
                    // The protocol level follows the protocol name ("MQTT", prefixed by its 2-byte length). The MQTT 5 CONNACK
                    // additionally ends with the (empty) properties.
                    case ConnectPacketType:
                        byte[] connAck = body[6] >= Mqtt5ProtocolLevel ? [0x20, 0x03, 0x00, 0x00, 0x00] : [0x20, 0x02, 0x00, 0x00];
                        await stream.WriteAsync(connAck, cancellationToken);
                        break;
                    case PingRequestPacketType:
                        await stream.WriteAsync(new byte[] { 0xD0, 0x00 }, cancellationToken);
                        break;
                    case DisconnectPacketType:
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // Disposed, or the client closed the connection
        }
    }
}
