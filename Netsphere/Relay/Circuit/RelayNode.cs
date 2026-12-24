// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

/// <summary>
/// Describes a relay hop and the key material needed to use it.
/// </summary>
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public sealed partial class RelayNode
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RelayNode"/> class. <see cref="RelayCircuit.AddRelay"/> creates it.
    /// </summary>
    /// <param name="assignRelayBlock">The request.</param>
    /// <param name="assignRelayResponse">The response of the relay node.</param>
    /// <param name="clientConnection">The connection to the relay node.</param>
    [Link(Primary = true, Name = "LinkedList", Type = ChainType.LinkedList)]
    [Link(Name = "RelayId", TargetMember = "RelayId", Type = ChainType.Unordered)]
    public RelayNode(AssignRelayBlock assignRelayBlock, AssignRelayResponse assignRelayResponse, ClientConnection clientConnection)
    {
        this.Endpoint = new(assignRelayResponse.InnerRelayId, clientConnection.DestinationEndpoint.EndPoint);
        if (assignRelayResponse.RelayNetAddress.IsValid)
        {
            this.Address = new(assignRelayResponse.OuterRelayId, assignRelayResponse.RelayNetAddress);
        }
        else
        {
            this.Address = new(this.Endpoint);
        }

        this.ClientConnection = clientConnection;
        this.InnerKeyAndNonce = assignRelayBlock.InnerKeyAndNonce.ToArray();
        this.OuterRelayId = assignRelayResponse.OuterRelayId;
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the relay id that this node uses.
    /// </summary>
    public RelayId RelayId => this.Endpoint.RelayId;

    /// <summary>
    /// Gets the relay id that other nodes use.
    /// </summary>
    public RelayId OuterRelayId { get; private set; }

    /// <summary>
    /// Gets the address of the relay.
    /// </summary>
    public NetAddress Address { get; private set; }

    /// <summary>
    /// Gets the endpoint of the relay with the relay id that this node uses.
    /// </summary>
    [Link(Type = ChainType.Unordered)]
    public NetEndpoint Endpoint { get; private set; }

    /// <summary>
    /// Gets the connection to the relay node.
    /// </summary>
    public ClientConnection ClientConnection { get; }

    internal byte[] InnerKeyAndNonce { get; private set; } = [];

    #endregion

    /// <inheritdoc/>
    public override string ToString()
        => this.Endpoint.IsValid ? $"In:{this.RelayId} Out:{this.OuterRelayId}{NetAddress.RelayIdSeparator}{this.Endpoint.EndPoint?.ToString()}" : string.Empty;

    internal void Remove()
    {// using (RelayCircuit.relayNodes.LockObject.EnterScope())
        if (this.Goshujin is not null)
        {
            this.Goshujin = null;

            this.Endpoint = default;
            this.ClientConnection.CloseInternal();
        }
    }
}
