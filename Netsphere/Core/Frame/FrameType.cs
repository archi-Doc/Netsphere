// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

/// <summary>
/// Identifies a frame carried inside an encrypted connection packet.
/// </summary>
public enum FrameType : ushort
{
    /// <summary>
    /// Closes the connection.
    /// </summary>
    Close,

    /// <summary>
    /// Acknowledges received genes.
    /// </summary>
    Ack,

    /// <summary>
    /// Carries the first gene (packet) of a transmission.
    /// </summary>
    FirstGene,

    /// <summary>
    /// Carries a following gene of a transmission.
    /// </summary>
    FollowingGene,

    /// <summary>
    /// Asks how much data of a stream the peer can receive.
    /// </summary>
    Knock,

    /// <summary>
    /// Answers <see cref="Knock"/>.
    /// </summary>
    KnockResponse,
    // Stream,
}
