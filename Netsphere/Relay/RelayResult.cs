// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Represents a result of relay operation.
/// </summary>
public enum RelayResult : byte
{
    /// <summary>
    /// The operation succeeded.
    /// </summary>
    Success,

    /// <summary>
    /// The connection to the relay node, or to the previous relay, is closed or did not respond.
    /// </summary>
    ConnectionFailure,

    /// <summary>
    /// The circuit already has the maximum number of relays.
    /// </summary>
    SerialRelayLimit,

    /// <summary>
    /// The node does not provide any more relays, or none at all.
    /// </summary>
    RelayExchangeLimit,

    /// <summary>
    /// The response or the endpoint of the relay is not valid.
    /// </summary>
    InvalidEndpoint,

    /// <summary>
    /// The relay node has already provided a relay for the connection of the request.
    /// </summary>
    DuplicateEndpoint,

    /// <summary>
    /// The circuit already contains the relay id.
    /// </summary>
    DuplicateRelayId,
}
