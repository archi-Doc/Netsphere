// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Provides fixed values for estimating maximum serialized sizes.
/// </summary>
public static class MaxHelper
{
    /// <summary>
    /// A value with the maximum serialized size of a <see cref="byte"/>.
    /// </summary>
    public const byte UInt8 = 0xBD;

    /// <summary>
    /// A value with the maximum serialized size of an <see cref="sbyte"/>.
    /// </summary>
    public const sbyte Int8 = unchecked((sbyte)0xBD);

    /// <summary>
    /// A value with the maximum serialized size of a <see cref="ushort"/>.
    /// </summary>
    public const ushort UInt16 = 0xBDBD;

    /// <summary>
    /// A value with the maximum serialized size of a <see cref="short"/>.
    /// </summary>
    public const short Int16 = unchecked((short)0xBDBD);

    /// <summary>
    /// A value with the maximum serialized size of a <see cref="uint"/>.
    /// </summary>
    public const uint UInt32 = 0xBDBDBDBD;

    /// <summary>
    /// A value with the maximum serialized size of an <see cref="int"/>.
    /// </summary>
    public const int Int32 = unchecked((int)0xBDBDBDBD);

    /// <summary>
    /// A value with the maximum serialized size of a <see cref="ulong"/>.
    /// </summary>
    public const ulong UInt64 = 0xBDBDBDBDBDBDBDBD;

    /// <summary>
    /// A value with the maximum serialized size of a <see cref="long"/>.
    /// </summary>
    public const long Int64 = unchecked((long)0xBDBDBDBDBDBDBDBD);

    /// <summary>
    /// A public key with the maximum serialized size.
    /// </summary>
    public static readonly SignaturePublicKey SignaturePublicKey;

    /// <summary>
    /// A signature with the maximum serialized size.
    /// </summary>
    public static readonly byte[] Signature;

    /// <summary>
    /// An identifier with the maximum serialized size.
    /// </summary>
    public static readonly Identifier Identifier;

    /// <summary>
    /// Three public keys with the maximum serialized size.
    /// </summary>
    public static readonly SignaturePublicKey[] Merger;

    static MaxHelper()
    {
        SignaturePublicKey = new SignaturePublicKey(UInt64, UInt64, UInt64, UInt64);
        Signature = new byte[CryptoSign.SignatureSize];
        Signature.AsSpan().Fill(UInt8);
        Identifier = new Identifier(UInt64, UInt64, UInt64, UInt64);
        Merger = [SignaturePublicKey, SignaturePublicKey, SignaturePublicKey,];
    }
}
