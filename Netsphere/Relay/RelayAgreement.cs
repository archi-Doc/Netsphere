// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Defines limits for relay allocations and forwarded traffic. The library does not use this type yet.
/// </summary>
[TinyhandObject]
public partial record RelayAgreement
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RelayAgreement"/> class.
    /// </summary>
    public RelayAgreement()
    {
        this.KnownMinimumRetentionMics = Mics.FromSeconds(5); // 5 seconds
    }

    /// <summary>
    /// Gets or sets the relay id used by other nodes.
    /// </summary>
    [Key(0)]
    public RelayId OuterRelayId { get; set; }

    /// <summary>
    /// Gets or sets the next node.
    /// </summary>
    [Key(1)]
    public NetNode OuterNode { get; set; } = default!;

    /// <summary>
    /// Gets or sets the minimum time in microseconds for which known nodes are remembered.
    /// </summary>
    [Key(2)]
    public long KnownMinimumRetentionMics { get; set; }

    /// <summary>
    /// Gets or sets the number of packets per second accepted from unknown nodes.
    /// </summary>
    [Key(3)]
    public int UnknownPacketsPerSecond { get; set; } = 0;
}
