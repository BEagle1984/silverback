// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Security.Cryptography;

namespace Silverback.Tests.Integration.TestTypes;

/// <summary>
///     An <see cref="ICryptoTransform" /> that wraps another transform and records its disposal.
/// </summary>
public sealed class DisposeTrackingCryptoTransform : ICryptoTransform
{
    private readonly ICryptoTransform _transform;

    public DisposeTrackingCryptoTransform(ICryptoTransform transform)
    {
        _transform = transform;
    }

    public bool IsDisposed { get; private set; }

    public bool CanReuseTransform => _transform.CanReuseTransform;

    public bool CanTransformMultipleBlocks => _transform.CanTransformMultipleBlocks;

    public int InputBlockSize => _transform.InputBlockSize;

    public int OutputBlockSize => _transform.OutputBlockSize;

    public int TransformBlock(byte[] inputBuffer, int inputOffset, int inputCount, byte[] outputBuffer, int outputOffset) =>
        _transform.TransformBlock(inputBuffer, inputOffset, inputCount, outputBuffer, outputOffset);

    public byte[] TransformFinalBlock(byte[] inputBuffer, int inputOffset, int inputCount) =>
        _transform.TransformFinalBlock(inputBuffer, inputOffset, inputCount);

    public void Dispose()
    {
        IsDisposed = true;
        _transform.Dispose();
    }
}
