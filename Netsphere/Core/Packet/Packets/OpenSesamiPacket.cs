// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

/// <summary>
/// Requests the address exposed by an OpenSesami-enabled relay.
/// </summary>
[TinyhandObject]
public sealed partial class OpenSesamiPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.OpenSesami;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSesamiPacket"/> class.
    /// </summary>
    public OpenSesamiPacket()
    {
    }
}

/// <summary>
/// Returns the address exposed by an OpenSesami-enabled relay.
/// </summary>
[TinyhandObject]
public sealed partial class OpenSesamiResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.OpenSesamiResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSesamiResponse"/> class.
    /// </summary>
    public OpenSesamiResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenSesamiResponse"/> class. It has the specified address.
    /// </summary>
    /// <param name="secretAddress">The direct address of the node.</param>
    public OpenSesamiResponse(NetAddress secretAddress)
    {
        this.SecretAddress = secretAddress;
    }

    /// <summary>
    /// Gets or sets the direct address of the node.
    /// </summary>
    [Key(0)]
    public NetAddress SecretAddress { get; set; }

    /// <inheritdoc/>
    public override string ToString()
        => $"{this.SecretAddress}";
}
