// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.InteropServices;

namespace Netsphere.Relay;

#pragma warning disable CS0649

/// <summary>
/// Defines the relay envelope containing addressing and encryption metadata.
/// </summary>
[StructLayout(LayoutKind.Explicit)]
public readonly struct RelayHeader
{
    // 32 bytes, RelayHeaderCode

    /// <summary>
    /// The length of the source and destination relay ids in bytes.
    /// </summary>
    public const int RelayIdLength = sizeof(RelayId) * 2; // SourceRelayId/DestinationRelayId

    /// <summary>
    /// The length of the unencrypted part in bytes.
    /// </summary>
    public const int PlainLength = 4; // Salt

    /// <summary>
    /// The length of the encrypted part in bytes.
    /// </summary>
    public const int CipherLength = 28; // 36; // Zero, NetAddress

    /// <summary>
    /// The length of the header in bytes, without the relay ids.
    /// </summary>
    public const int Length = PlainLength + CipherLength;

    /// <summary>
    /// The length of the authentication tag in bytes.
    /// </summary>
    public const int TagSize = Aegis128L.MinTagSize;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayHeader"/> struct.
    /// </summary>
    /// <param name="salt">The salt.</param>
    /// <param name="netAddress">The destination or the source of the packet.</param>
    public RelayHeader(uint salt, NetAddress netAddress)
    {
        this.Salt = salt;
        this.NetAddress = netAddress;
    }

    /// <summary>
    /// The salt from which the nonce is created.
    /// </summary>
    [FieldOffset(0)]
    public readonly uint Salt; // 4 bytes

    // The byte sequence starting from zero is subject to encryption.

    /// <summary>
    /// Zero in a packet that has been decrypted completely.
    /// </summary>
    [FieldOffset(4)]
    public readonly uint Zero; // 4 bytes.

    /// <summary>
    /// The destination of an outgoing packet, or the source of an incoming packet.
    /// </summary>
    [FieldOffset(8)]
    public readonly NetAddress NetAddress; // 24 bytes
}
