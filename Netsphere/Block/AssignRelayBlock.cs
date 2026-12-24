// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

/// <summary>
/// Requests a relay allocation with incoming-traffic permissions and key material.
/// </summary>
[TinyhandObject(ReservedKeyCount = 2)]
public partial class AssignRelayBlock
{
    /// <summary>
    /// The size of the key material in bytes.
    /// </summary>
    public const int KeyAndNonceSize = 32;

    internal AssignRelayBlock(bool allowOpenSesami, bool allowUnknownIncoming)
    {
        this.AllowOpenSesami = allowOpenSesami;
        this.AllowUnknownIncoming = allowUnknownIncoming;
        this.InnerKeyAndNonce = new byte[KeyAndNonceSize];
        RandomVault.Default.NextBytes(this.InnerKeyAndNonce);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AssignRelayBlock"/> class. It is used by the deserializer. Create an instance with <see cref="RelayCircuit.NewAssignRelayBlock()"/>.
    /// </summary>
    protected AssignRelayBlock()
    {
    }

    /// <summary>
    /// Gets or sets a value indicating whether other nodes may ask for the direct address of the node behind the relay. The feature is currently disabled in the library.
    /// </summary>
    [Key(0)]
    public bool AllowOpenSesami { get; protected set; }

    /// <summary>
    /// Gets or sets a value indicating whether the relay accepts packets from unknown nodes.
    /// </summary>
    [Key(1)]
    public bool AllowUnknownIncoming { get; protected set; }

    /// <summary>
    /// Gets or sets the key material for the packets between the node and the relay.
    /// </summary>
    [Key(2)]
    public byte[] InnerKeyAndNonce { get; protected set; } = [];

    // [Key(3)]
    // public Linkage? Linkage { get; private set; }
}

/// <summary>
/// Contains the result, relay identifiers, and limits of a relay allocation.
/// </summary>
[TinyhandObject]
public partial class AssignRelayResponse
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AssignRelayResponse"/> class. It has the specified values.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="innerRelayId">The relay id used by the owner of the relay.</param>
    /// <param name="outerRelayId">The relay id used by other nodes.</param>
    /// <param name="relayPoint">The number of packets the relay forwards.</param>
    /// <param name="retensionMics">The time in microseconds after which an unused relay is removed.</param>
    /// <param name="relayNetNode">The relay node, or <see langword="null"/> if its address is unknown.</param>
    public AssignRelayResponse(RelayResult result, RelayId innerRelayId, RelayId outerRelayId, long relayPoint, long retensionMics, NetNode? relayNetNode)
    {
        this.Result = result;
        this.InnerRelayId = innerRelayId;
        this.OuterRelayId = outerRelayId;
        this.RelayPoint = relayPoint;
        this.RetensionMics = retensionMics;
        this.RelayNetAddress = relayNetNode is null ? default : relayNetNode.Address;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AssignRelayResponse"/> class. It is used by the deserializer.
    /// </summary>
    protected AssignRelayResponse()
    {
    }

    /// <summary>
    /// Gets or sets the result. The other values are meaningful only for <see cref="RelayResult.Success"/>.
    /// </summary>
    [Key(0)]
    public RelayResult Result { get; protected set; }

    /// <summary>
    /// Gets or sets the relay id used by the owner of the relay.
    /// </summary>
    [Key(1)]
    public RelayId InnerRelayId { get; protected set; }

    /// <summary>
    /// Gets or sets the relay id used by other nodes (<see cref="NetAddress.RelayId"/>).
    /// </summary>
    [Key(2)]
    public RelayId OuterRelayId { get; protected set; }

    /// <summary>
    /// Gets or sets the number of packets the relay forwards before it is removed.
    /// </summary>
    [Key(3)]
    public long RelayPoint { get; protected set; }

    /// <summary>
    /// Gets or sets the time in microseconds after which an unused relay is removed.
    /// </summary>
    [Key(4)]
    public long RetensionMics { get; protected set; }

    /// <summary>
    /// Gets or sets the address of the relay node, if it is known.
    /// </summary>
    [Key(5)]
    public NetAddress RelayNetAddress { get; protected set; }
}
