// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Responder;

namespace Netsphere.Relay;

/// <summary>
/// Decides whether and how this node provides relays for other nodes. Register an implementation in the service collection; the default is <see cref="NoRelayControl"/>.
/// </summary>
public interface IRelayControl
{
    /// <summary>
    /// Gets the maximum number of relays that this node provides. A node provides at most 16,384 relays, also when the value is larger, because each relay uses two of the 65,535 relay ids.
    /// </summary>
    int MaxRelayExchanges { get; }

    /// <summary>
    /// Gets the time in microseconds after which an unused relay is removed.
    /// </summary>
    long DefaultRelayRetensionMics { get; }

    /// <summary>
    /// Gets the maximum number of relay points of a relay. A relay uses one point for each packet and is removed when no points are left.
    /// </summary>
    long DefaultMaxRelayPoint { get; }

    /// <summary>
    /// Gets the minimum interval in microseconds between packets from unknown nodes. More frequent packets are discarded, and zero discards all of them.
    /// </summary>
    long DefaultRestrictedIntervalMics { get; }

    /// <summary>
    /// Registers the handler of relay requests. <see cref="NetTerminal"/> calls this method.
    /// </summary>
    /// <param name="responders">The collection to which the handler is added.</param>
    void RegisterResponder(ResponderControl responders)
    {
    }
}
