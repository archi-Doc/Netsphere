// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Core;

/// <summary>
/// The requests that end when a connection is closed, as this node sees them. The close frame names them, so a request that was created afterwards does not end with the closing, although the network may have delivered it first.<br/>
/// An application that connects for each group of operations opens the connection again as soon as it has closed it. The close frame and the next request then leave at the same time, and any jitter of the network can swap them.
/// </summary>
/// <param name="Created">The last ended request of this node, which its client side has created. 0: there is no client side.</param>
/// <param name="Received">The last ended request of the peer, which its server side has received. 0: there is no server side, or no request had arrived.</param>
internal readonly record struct ClosedRequests(uint Created, uint Received)
{
    /// <summary>
    /// Gets the last ended request of the direction to which a side of the connection belongs.
    /// </summary>
    /// <param name="connection">The client side or the server side.</param>
    /// <returns>The id, or 0.</returns>
    public uint GetLastId(Connection connection)
        => connection.IsClient ? this.Created : this.Received;

    /// <summary>
    /// Adds the requests of a side of the connection.
    /// </summary>
    /// <param name="connection">The client side or the server side, which is closed or about to be closed.</param>
    /// <returns>The new value.</returns>
    public ClosedRequests Add(Connection connection)
        => connection.IsClient ? this with { Created = connection.LastRequestId, } : this with { Received = connection.LastRequestId, };
}
