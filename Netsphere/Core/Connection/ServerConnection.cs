// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Netsphere.Packet;

namespace Netsphere;

/// <summary>
/// Represents the server side of a connection, which was opened by a client.
/// </summary>
/// <remarks>Get it from <see cref="TransmissionContext.ServerConnection"/> while a request is handled. <see cref="GetContext()"/> controls its services and holds the authentication token of the client.</remarks>
[ValueLinkObject(Isolation = IsolationLevel.Serializable, Restricted = true)]
public sealed partial class ServerConnection : Connection, IEquatable<ServerConnection>, IComparable<ServerConnection>
{
    #region FieldAndProperty

    /// <inheritdoc/>
    public override bool IsClient => false;

    /// <inheritdoc/>
    public override bool IsServer => true;

    /// <summary>
    /// Gets the client side of this connection, or <see langword="null"/> until <see cref="PrepareBidirectionalConnection"/> is called.
    /// </summary>
    public ClientConnection? BidirectionalConnection
    {
        get => Volatile.Read(ref this.bidirectionalConnection);
        internal set => Interlocked.Exchange(ref this.bidirectionalConnection, value);
    } // lock (this.ConnectionTerminal.clientConnections.SyncObject)

    internal ushort InnerRelayId { get; set; }

    /// <summary>
    /// Gets or sets the node that the connect packet named as its sender, until <see cref="ConfirmSourceNode"/> records it.
    /// </summary>
    internal NetNode? SourceNode
    {
        get => Volatile.Read(ref this.sourceNode);
        set => Volatile.Write(ref this.sourceNode, value);
    }

    private ServerConnectionContext context;

    private ClientConnection? bidirectionalConnection;

    private NetNode? sourceNode;

    #endregion

    [Link(Primary = true, Type = ChainType.Unordered, TargetMember = "ConnectionId")]
    [Link(Type = ChainType.Unordered, Name = "DestinationEndpoint", TargetMember = "DestinationEndpoint")]
    internal ServerConnection(PacketTerminal packetTerminal, ConnectionTerminal connectionTerminal, ulong connectionId, NetNode node, NetEndpoint endPoint)
        : base(packetTerminal, connectionTerminal, connectionId, node, endPoint)
    {// CreateServerConnection (Client->Server)
        this.context = this.NetBase.NewServerConnectionContext(this);
    }

    internal ServerConnection(ClientConnection clientConnection)
        : base(clientConnection)
    {// CreateServerConnection (Bidirectional)
        this.BidirectionalConnection = clientConnection;
        this.context = this.NetBase.NewServerConnectionContext(this);
    }

    /// <summary>
    /// Gets the context of this connection, which holds its services and its authentication token.
    /// </summary>
    /// <returns>The context created by <see cref="NetUnit.NewServerConnectionContext"/>.</returns>
    public ServerConnectionContext GetContext()
        => this.context;

    /// <summary>
    /// Gets the context of this connection as an application-defined type.
    /// </summary>
    /// <typeparam name="TContext">The type created by <see cref="NetUnit.NewServerConnectionContext"/>.</typeparam>
    /// <returns>The context.</returns>
    /// <exception cref="InvalidCastException">The context has another type.</exception>
    public TContext GetContext<TContext>()
        where TContext : ServerConnectionContext
        => (TContext)this.context;

    /// <summary>
    /// Gets the client side of this connection, which calls services of the connected client.
    /// </summary>
    /// <returns>The client connection. Repeated calls return the same instance while the connection is open. Disposing it closes this connection as well.</returns>
    /// <remarks>The client must have called <see cref="ClientConnection.PrepareBidirectionalConnection"/> and enabled the services. See also <see cref="INetServiceWithConnectBidirectionally"/>.</remarks>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public ClientConnection PrepareBidirectionalConnection()
        => this.ConnectionTerminal.PrepareBidirectionalConnection(this);

    /// <summary>
    /// Determines whether both instances have the same connection id.
    /// </summary>
    /// <param name="other">The connection to compare.</param>
    /// <returns><see langword="true"/> if the ids are equal.</returns>
    public bool Equals(ServerConnection? other)
    {
        if (other is null)
        {
            return false;
        }

        return this.ConnectionId == other.ConnectionId;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => (int)this.ConnectionId;

    /// <summary>
    /// Compares the connection ids.
    /// </summary>
    /// <param name="other">The connection to compare.</param>
    /// <returns>A negative value, zero, or a positive value.</returns>
    public int CompareTo(ServerConnection? other)
    {
        if (other is null)
        {
            return 1;
        }

        if (this.ConnectionId < other.ConnectionId)
        {
            return -1;
        }
        else if (this.ConnectionId > other.ConnectionId)
        {
            return 1;
        }
        else
        {
            return 0;
        }
    }

    /// <summary>
    /// Closes the connection and notifies the client; an alias for <see cref="Connection.Dispose"/>.
    /// </summary>
    public void Close()
        => this.Dispose();

    internal bool TryClearBidirectionalConnection(ClientConnection expected)
        => ReferenceEquals(Interlocked.CompareExchange(ref this.bidirectionalConnection, null, expected), expected);

    internal void ConfirmSourceNode()
    {// Called when the first packet of the connection has been authenticated: the client holds the key that the node names, and it has received the response of the handshake at the address.
        // Until then the node is a claim of a plaintext datagram, which must not become a confirmed node.
        if (Interlocked.Exchange(ref this.sourceNode, null) is { } node)
        {
            this.NetTerminal.NetStats.NodeControl.TryAddActiveNode(node);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal override void UpdateLastEventMics()
    {
        var mics = Mics.FastSystem;
        this.LastEventMics = mics;
        this.BidirectionalConnection?.LastEventMics = mics;
    }

    internal override void OnStateChanged()
    {
        if (this.CurrentState == State.Disposed)
        {// Disposed
            this.context.DisposeActual();
        }
    }
}
