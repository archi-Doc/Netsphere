// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

/// <summary>
/// Requests a UDP hole-punch message, optionally through a relay.
/// </summary>
[TinyhandObject]
public sealed partial class PunchPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.Punch;

    /// <summary>
    /// Initializes a new instance of the <see cref="PunchPacket"/> class. It is used by the deserializer.
    /// </summary>
    public PunchPacket()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PunchPacket"/> class. It has the specified endpoints.
    /// </summary>
    /// <param name="relayEndpoint">The endpoint of the node to which the receiver passes the request, or <see langword="default"/> if the receiver itself sends the packet.</param>
    /// <param name="destinationEndpoint">The endpoint that receives a <see cref="PunchPacketResponse"/>.</param>
    public PunchPacket(NetEndpoint relayEndpoint, NetEndpoint destinationEndpoint)
    {
        this.RelayEndpoint = relayEndpoint;
        this.DestinationEndpoint = destinationEndpoint;
    }

    /// <summary>
    /// Gets or sets the endpoint of the node to which the receiver passes the request. If it is not valid, the receiver itself sends the packet.
    /// </summary>
    [Key(0)]
    public NetEndpoint RelayEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the endpoint that receives a <see cref="PunchPacketResponse"/>. Sending it opens the NAT of the sender for this endpoint.
    /// </summary>
    [Key(1)]
    public NetEndpoint DestinationEndpoint { get; set; }

    /// <inheritdoc/>
    public override string ToString()
    {
        if (this.RelayEndpoint.IsValid)
        {
            return $"{this.RelayEndpoint}->{this.DestinationEndpoint}";
        }
        else
        {
            return $"->{this.DestinationEndpoint}";
        }
    }
}

/// <summary>
/// Acknowledges a UDP hole-punch request.
/// </summary>
[TinyhandObject]
public sealed partial class PunchPacketResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.PunchResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="PunchPacketResponse"/> class.
    /// </summary>
    public PunchPacketResponse()
    {
    }
}
