// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

/// <summary>
/// Carries a ping request with an optional message.
/// </summary>
[TinyhandObject]
public sealed partial class PingPacket : IPacket
{
    /// <summary>
    /// The maximum length of the message. Longer messages are truncated.
    /// </summary>
    public const int MaxMessageLength = 32;

    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.Ping;

    /// <summary>
    /// Initializes a new instance of the <see cref="PingPacket"/> class.
    /// </summary>
    public PingPacket()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PingPacket"/> class. It has the specified message.
    /// </summary>
    /// <param name="message">The message, at most <see cref="MaxMessageLength"/> characters.</param>
    public PingPacket(string message)
    {
        this.Message = message;
    }

    /// <summary>
    /// Gets the message.
    /// </summary>
    [Key(0)]
    [MaxLength(MaxMessageLength)]
    public partial string Message { get; private set; } = string.Empty;

    /// <inheritdoc/>
    public override string ToString() => $"{this.Message}";
}

/// <summary>
/// Returns the observed sender endpoint and responding node information.
/// </summary>
[TinyhandObject]
public sealed partial class PingPacketResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.PingResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="PingPacketResponse"/> class. It is used by the deserializer.
    /// </summary>
    public PingPacketResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PingPacketResponse"/> class. It has the specified values.
    /// </summary>
    /// <param name="endpoint">The endpoint from which the ping arrived.</param>
    /// <param name="message">The name of the responding node.</param>
    /// <param name="netsphereId">The network number of the responding node.</param>
    public PingPacketResponse(NetEndpoint endpoint, string message, int netsphereId)
    {
        this.SourceEndpoint = endpoint;
        this.Message = message;
        this.NetsphereId = netsphereId;
    }

    [Key(0, PropertyName = "Message", PropertyAccessibility = PropertyAccessibility.ProtectedSetter)]
    [MaxLength(PingPacket.MaxMessageLength)]
    private string _message = string.Empty;

    /// <summary>
    /// Gets or sets the endpoint of the pinging node as the responding node sees it. Behind a NAT this is the public endpoint.
    /// </summary>
    [Key(1)]
    public NetEndpoint SourceEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the network number of the responding node (<see cref="NetOptions.NetsphereId"/>).
    /// </summary>
    [Key(2)]
    public int NetsphereId { get; set; }

    /// <inheritdoc/>
    public override string ToString()
    {
        if (string.IsNullOrEmpty(this.Message))
        {
            return $"{this.SourceEndpoint} {this.NetsphereId}";
        }
        else
        {
            return $"{this.Message} {this.SourceEndpoint} {this.NetsphereId}";
        }
    }
}
