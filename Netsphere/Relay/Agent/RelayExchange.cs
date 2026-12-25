// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
internal partial class RelayExchange
{
    [Link(Primary = true, Name = "LinkedList", Type = ChainType.LinkedList)]
    public RelayExchange(IRelayControl relayControl, RelayId innerRelayId, RelayId outerRelayId, ServerConnection serverConnection, AssignRelayBlock block)
    {
        this.InnerRelayId = innerRelayId;
        this.OuterRelayId = outerRelayId;
        this.ServerConnection = serverConnection;
        this.ServerConnection.InnerRelayId = innerRelayId;
        this.LastAccessMics = Mics.FastSystem;

        this.InnerKeyAndNonce = block.InnerKeyAndNonce.ToArray();

        this.RelayRetensionMics = relayControl.DefaultRelayRetensionMics;
        this.RestrictedIntervalMics = relayControl.DefaultRestrictedIntervalMics;
        this.AllowUnknownIncoming = block.AllowUnknownIncoming;
        this.AllowOpenSesami = block.AllowOpenSesami;
    }

    #region FieldAndProperty

    [Link(Type = ChainType.Unordered, Name = "RelayId", GenerateValue = false)]
    public RelayId InnerRelayId { get; private set; }

    [Link(UnsafeTargetChain = "RelayIdChain", GenerateValue = false)]
    public RelayId OuterRelayId { get; private set; }

    public ServerConnection ServerConnection { get; }

    public NetEndpoint OuterEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the remaining relay points.
    /// </summary>
    public long RelayPoint { get; internal set; }

    public long LastAccessMics { get; private set; }

    /// <summary>
    /// Gets the duration for maintaining the relay circuit.<br/>
    /// If no packets are received during this time, the relay circuit will be released.
    /// </summary>
    public long RelayRetensionMics { get; private set; }

    /// <summary>
    /// Gets the reception interval for packets from restricted nodes (unknown nodes) To protect the relay.<br/>
    /// Packets received more frequently than this interval will be discarded.<br/>
    /// If set to 0, all packets from unknown nodes will be discarded.
    /// </summary>
    public long RestrictedIntervalMics { get; private set; }

    public bool AllowOpenSesami { get; private set; }

    public bool AllowUnknownIncoming { get; private set; }

    /// <summary>
    /// Gets or sets when a packet from an unknown node was last accepted; the restricted interval applies per exchange.
    /// </summary>
    internal long LastRestrictedMics { get; set; }

    internal byte[] InnerKeyAndNonce { get; private set; }

    internal byte[] OuterKeyAndNonce { get; set; } = [];

    private uint salt = RandomVault.Default.NextUInt32(); // using (RelayAgent.items.LockObject.EnterScope()), a counter with a random start.

    #endregion

    public bool DecrementAndCheck()
    {// using (RelayAgent.items.LockObject.EnterScope())
        if (this.RelayPoint-- <= 0)
        {// All RelayPoints have been exhausted.
            this.Remove();
            return false;
        }
        else
        {
            this.LastAccessMics = Mics.FastSystem;
            return true;
        }
    }

    public override string ToString()
        => $"RelayExchange {this.ServerConnection.DestinationEndpoint.ToString()} Inner {this.InnerRelayId} -> Outer {this.OuterRelayId}";

    /// <summary>
    /// Gets the salt of the next packet that this relay wraps for the owner of the exchange.<br/>
    /// The salts of an exchange follow each other and have the highest bit set, so they repeat neither among themselves nor with those of the owner, who uses the same keys (see <see cref="RelaySalt"/>).
    /// </summary>
    /// <returns>The salt.</returns>
    internal uint NewSalt()
    {// using (RelayAgent.items.LockObject.EnterScope())
        return (this.salt++ & RelaySalt.ValueMask) | RelaySalt.RelayBit;
    }

    internal void Remove()
    {// using (RelayAgent.items.LockObject.EnterScope())
        if (this.Goshujin is not null)
        {
            this.Goshujin = null;

            this.InnerRelayId = default;
            this.OuterRelayId = default;
            this.OuterEndpoint = default;
            this.ServerConnection.InnerRelayId = 0; // A reopened connection must not act on an id that a later exchange may reuse.

            this.ServerConnection.CloseInternal();
        }
    }
}
