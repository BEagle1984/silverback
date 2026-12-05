// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Diagnostics.CodeAnalysis;

namespace Silverback.Tests.Extended.Benchmarks.VersionComparison.Scenarios;

/// <summary>
///     The message produced and consumed by the mocked broker benchmarks, serialized as JSON.
/// </summary>
[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global", Justification = "Serialized as JSON")]
public sealed record SampleMessage(string Id, string Name, string Payload)
{
    /// <summary>
    ///     Creates a message whose JSON representation is about 200 bytes.
    /// </summary>
    /// <returns>
    ///     The <see cref="SampleMessage" />.
    /// </returns>
    public static SampleMessage Create() => Create(100);

    /// <summary>
    ///     Creates a message whose JSON representation is about 80 bytes longer than the payload.
    /// </summary>
    /// <param name="payloadLength">
    ///     The number of (ASCII) characters of the payload.
    /// </param>
    /// <returns>
    ///     The <see cref="SampleMessage" />.
    /// </returns>
    public static SampleMessage Create(int payloadLength) =>
        new("0f8fad5bd9cb469fa16570867728950e", "Benchmark message", new string('x', payloadLength));
}
