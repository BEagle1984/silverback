// Copyright (c) 2026 Sergio Aquilini
// This code is licensed under MIT license (see LICENSE file for details)

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Threading;

namespace Silverback.Tests.Integration.TestTypes;

/// <summary>
///     An AES <see cref="SymmetricAlgorithm" />, registered in the <see cref="CryptoConfig" /> as <see cref="AlgorithmName" />, that tracks
///     the disposal of the <see cref="ICryptoTransform" /> instances it creates and the initialization vector arrays it returns, to check
///     that they are cleared.
/// </summary>
public sealed class DisposeTrackingAes : SymmetricAlgorithm
{
    public const string AlgorithmName = "Silverback.Tests.DisposeTrackingAes";

    // The algorithm is instantiated by the CryptoConfig, so the transforms are collected in the async flow of the test that tracks them
    private static readonly AsyncLocal<List<DisposeTrackingCryptoTransform>?> CreatedTransforms = new();

    private static readonly AsyncLocal<List<byte[]>?> ReturnedInitializationVectors = new();

    private readonly Aes _aes = Aes.Create();

    static DisposeTrackingAes()
    {
        CryptoConfig.AddAlgorithm(typeof(DisposeTrackingAes), AlgorithmName);
    }

    public override int BlockSize
    {
        get => _aes.BlockSize;
        set => _aes.BlockSize = value;
    }

    public override int FeedbackSize
    {
        get => _aes.FeedbackSize;
        set => _aes.FeedbackSize = value;
    }

    public override byte[] IV
    {
        get
        {
            byte[] initializationVector = _aes.IV;
            ReturnedInitializationVectors.Value?.Add(initializationVector);
            return initializationVector;
        }

        set => _aes.IV = value;
    }

    public override byte[] Key
    {
        get => _aes.Key;
        set => _aes.Key = value;
    }

    public override int KeySize
    {
        get => _aes.KeySize;
        set => _aes.KeySize = value;
    }

    public override KeySizes[] LegalBlockSizes => _aes.LegalBlockSizes;

    public override KeySizes[] LegalKeySizes => _aes.LegalKeySizes;

    public override CipherMode Mode
    {
        get => _aes.Mode;
        set => _aes.Mode = value;
    }

    public override PaddingMode Padding
    {
        get => _aes.Padding;
        set => _aes.Padding = value;
    }

    /// <summary>
    ///     Starts collecting the transforms created in the current async flow.
    /// </summary>
    /// <returns>
    ///     The list that receives the created transforms.
    /// </returns>
    public static IReadOnlyList<DisposeTrackingCryptoTransform> TrackCreatedTransforms()
    {
        List<DisposeTrackingCryptoTransform> transforms = [];
        CreatedTransforms.Value = transforms;
        return transforms;
    }

    /// <summary>
    ///     Starts collecting the initialization vector arrays returned in the current async flow.
    /// </summary>
    /// <returns>
    ///     The list that receives the returned initialization vector arrays.
    /// </returns>
    public static IReadOnlyList<byte[]> TrackReturnedInitializationVectors()
    {
        List<byte[]> initializationVectors = [];
        ReturnedInitializationVectors.Value = initializationVectors;
        return initializationVectors;
    }

    [SuppressMessage("ReSharper", "InconsistentNaming", Justification = "Matches the base method parameter name")]
    public override ICryptoTransform CreateDecryptor(byte[] rgbKey, byte[]? rgbIV) => Track(_aes.CreateDecryptor(rgbKey, rgbIV));

    [SuppressMessage("ReSharper", "InconsistentNaming", Justification = "Matches the base method parameter name")]
    [SuppressMessage("Security", "CA5401:Do not use CreateEncryptor with non-default IV", Justification = "Delegates to the wrapped algorithm")]
    public override ICryptoTransform CreateEncryptor(byte[] rgbKey, byte[]? rgbIV) => Track(_aes.CreateEncryptor(rgbKey, rgbIV));

    public override void GenerateIV() => _aes.GenerateIV();

    public override void GenerateKey() => _aes.GenerateKey();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _aes.Dispose();

        base.Dispose(disposing);
    }

    private static DisposeTrackingCryptoTransform Track(ICryptoTransform transform)
    {
        DisposeTrackingCryptoTransform trackingTransform = new(transform);
        CreatedTransforms.Value?.Add(trackingTransform);
        return trackingTransform;
    }
}
