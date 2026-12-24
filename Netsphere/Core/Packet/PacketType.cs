// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

/// <summary>
/// Identifies datagram requests, responses, and protected connection packets.
/// </summary>
public enum PacketType : ushort
{
    // Packet types (0-127)

    /// <summary>
    /// Requests a connection (<see cref="ConnectPacket"/>).
    /// </summary>
    Connect = 0,

    /// <summary>
    /// Requests a reply (<see cref="PingPacket"/>).
    /// </summary>
    Ping,

    /// <summary>
    /// Requests a packet to another endpoint for NAT traversal (<see cref="PunchPacket"/>).
    /// </summary>
    Punch,

    /// <summary>
    /// Requests the public key of a node (<see cref="GetInformationPacket"/>).
    /// </summary>
    GetInformation,

    /// <summary>
    /// Requests the state of a relay (<see cref="Netsphere.Relay.PingRelayPacket"/>).
    /// </summary>
    PingRelay,

    /// <summary>
    /// Requests version information (<see cref="Netsphere.Relay.GetVersionPacket"/>).
    /// </summary>
    GetVersion,

    /// <summary>
    /// Publishes version information (<see cref="Netsphere.Relay.UpdateVersionPacket"/>).
    /// </summary>
    UpdateVersion,

    /// <summary>
    /// Requests the direct address of a node behind a relay (<see cref="OpenSesamiPacket"/>).
    /// </summary>
    OpenSesami,

    // Response packet types (128-255)

    /// <summary>
    /// Answers <see cref="Connect"/>.
    /// </summary>
    ConnectResponse = 128,

    /// <summary>
    /// Answers <see cref="Ping"/>.
    /// </summary>
    PingResponse,

    /// <summary>
    /// Answers <see cref="Punch"/>.
    /// </summary>
    PunchResponse,

    /// <summary>
    /// Answers <see cref="GetInformation"/>.
    /// </summary>
    GetInformationResponse,

    /// <summary>
    /// Answers <see cref="PingRelay"/>.
    /// </summary>
    PingRelayResponse,

    /// <summary>
    /// Answers <see cref="GetVersion"/>.
    /// </summary>
    GetVersionResponse,

    /// <summary>
    /// Answers <see cref="UpdateVersion"/>.
    /// </summary>
    UpdateVersionResponse,

    /// <summary>
    /// Answers <see cref="OpenSesami"/>.
    /// </summary>
    OpenSesamiResponse,

    // Protected types (256-383)

    /// <summary>
    /// Carries encrypted data of a connection.
    /// </summary>
    Protected = 256,

    // Protected response types (384-512)

    /// <summary>
    /// Reserved for encrypted responses.
    /// </summary>
    ProtectedResponse = 384,
}
