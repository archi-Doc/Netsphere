// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

/// <summary>
/// Disables relays, so that this node does not forward packets for others. This is the default.
/// </summary>
public class NoRelayControl : IRelayControl
{
    /// <summary>
    /// A shared instance.
    /// </summary>
    public static readonly IRelayControl Instance = new NoRelayControl();

    /// <inheritdoc/>
    public int MaxRelayExchanges
        => 0;

    /// <inheritdoc/>
    public long DefaultRelayRetensionMics
        => 0;

    /// <inheritdoc/>
    public long DefaultMaxRelayPoint
        => 0;

    /// <inheritdoc/>
    public long DefaultRestrictedIntervalMics
        => 0;
}
