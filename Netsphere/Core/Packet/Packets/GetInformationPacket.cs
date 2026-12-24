// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere.Packet;

/// <summary>
/// Requests a node's encryption public key and advertised node address.
/// </summary>
[TinyhandObject]
public partial class GetInformationPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.GetInformation;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetInformationPacket"/> class.
    /// </summary>
    public GetInformationPacket()
    {
    }
}

/// <summary>
/// Returns a node's encryption public key and optional advertised node address.
/// </summary>
[TinyhandObject]
public partial class GetInformationPacketResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.GetInformationResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetInformationPacketResponse"/> class. It is used by the deserializer.
    /// </summary>
    public GetInformationPacketResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GetInformationPacketResponse"/> class. It has the specified values.
    /// </summary>
    /// <param name="publicKey">The public key of the node.</param>
    /// <param name="ownNetNode">The public address and key of the node, or <see langword="null"/> if the address is unknown.</param>
    public GetInformationPacketResponse(EncryptionPublicKey publicKey, NetNode? ownNetNode)
    {
        this.PublicKey = publicKey;
        this.OwnNetNode = ownNetNode;
    }

    /// <summary>
    /// Gets the public key of the node. It is not verified.
    /// </summary>
    [Key(0)]
    public EncryptionPublicKey PublicKey { get; private set; }

    /// <summary>
    /// Gets the public address and key of the node, or <see langword="null"/> if the address is unknown.
    /// </summary>
    [Key(1)]
    public NetNode? OwnNetNode { get; private set; }
}
