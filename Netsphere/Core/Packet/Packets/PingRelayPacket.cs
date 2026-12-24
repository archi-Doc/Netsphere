// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Packet;

namespace Netsphere.Relay;

/// <summary>
/// Requests relay status information.
/// </summary>
[TinyhandObject]
public sealed partial class PingRelayPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.PingRelay;

    /// <summary>
    /// Initializes a new instance of the <see cref="PingRelayPacket"/> class.
    /// </summary>
    public PingRelayPacket()
    {
    }
}

/// <summary>
/// Returns remaining relay points, retention time, and the outer endpoint.
/// </summary>
[TinyhandObject]
public sealed partial class PingRelayResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.PingRelayResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="PingRelayResponse"/> class. It is used by the deserializer.
    /// </summary>
    public PingRelayResponse()
    {
    }

    internal PingRelayResponse(RelayExchange exchange)
    {
        this.RelayPoint = exchange.RelayPoint;
        this.OuterEndPoint = exchange.OuterEndpoint.IsValid ? exchange.OuterEndpoint : null; // Assigning the struct directly would always set a value, so IsOutermost would never be true.
        this.RelayRetensionMics = exchange.RelayRetensionMics;
    }

    /// <summary>
    /// Gets the remaining number of packets the relay forwards.
    /// </summary>
    [Key(0)]
    public long RelayPoint { get; private set; }

    /// <summary>
    /// Gets the endpoint of the next relay, or <see langword="null"/> if this is the outermost relay.
    /// </summary>
    [Key(1)]
    public NetEndpoint? OuterEndPoint { get; private set; }

    /// <summary>
    /// Gets the time in microseconds after which the relay is removed if it is not used.
    /// </summary>
    [Key(2)]
    public long RelayRetensionMics { get; private set; }

    /// <summary>
    /// Gets a value indicating whether this is the outermost relay of the circuit.
    /// </summary>
    public bool IsOutermost
        => this.OuterEndPoint is null;

    /// <inheritdoc/>
    public override string ToString()
    {
        var outerRelay = this.OuterEndPoint is null ? string.Empty : $", OuterRelayAddress: {this.OuterEndPoint}";

        return $"RelayPoint: {this.RelayPoint}{outerRelay}, RetensionMics: {this.RelayRetensionMics.MicsToTimeSpanString()}";
    }
}
