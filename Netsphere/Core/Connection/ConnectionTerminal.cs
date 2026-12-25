// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;

#pragma warning disable SA1214
#pragma warning disable SA1401 // Fields should be private

namespace Netsphere;

/// <summary>
/// Creates, tracks, and closes client and server connections.
/// </summary>
public class ConnectionTerminal
{
    // ConnectionStateCode: Open -> Closed -> Disposed

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionTerminal"/> class. <see cref="NetTerminal"/> creates it.
    /// </summary>
    /// <param name="serviceProvider">The provider that creates service objects.</param>
    /// <param name="netTerminal">The owner.</param>
    public ConnectionTerminal(IServiceProvider serviceProvider, NetTerminal netTerminal)
    {
        this.ServiceProvider = serviceProvider;
        this.NetBase = netTerminal.NetBase;
        this.NetTerminal = netTerminal;
        this.AckQueue = new(this);
        this.packetTerminal = this.NetTerminal.PacketTerminal;
        this.netStats = this.NetTerminal.NetStats;
        this.CongestionControlList.AddFirst(this.NoCongestionControl);

        this.logger = this.NetTerminal.LogUnit.RootLogService.GetLogger<ConnectionTerminal>();
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the options and keys of this node.
    /// </summary>
    public NetBase NetBase { get; }

    internal IServiceProvider ServiceProvider { get; }

    internal LogUnit LogUnit => this.NetTerminal.LogUnit;

    internal NetTerminal NetTerminal { get; }

    internal AckBuffer AckQueue { get; }

    internal ICongestionControl NoCongestionControl { get; } = new NoCongestionControl();

    internal uint ReceiveTransmissionGap { get; private set; }

    internal int MaxUnauthenticatedServerConnections { get; set; } = 65_536; // Limits the memory. It must not be small, because reaching it rejects every new client.

    internal readonly Lock LockSend = new();
    internal UnorderedLinkedList<Connection> SendList = new(); // using (this.LockSend.EnterScope())
    internal UnorderedLinkedList<Connection> CongestedList = new(); // using (this.LockSend.EnterScope())

    // lock (this.CongestionControlList)
    internal UnorderedLinkedList<ICongestionControl> CongestionControlList = new();

    private static readonly long AdditionalServerMics = Mics.FromSeconds(1);

    private long lastCongestionControlMics;

    private readonly PacketTerminal packetTerminal;
    private readonly NetStats netStats;
    private readonly ILogger logger;

    private readonly ClientConnection.GoshujinClass clientConnections = new();
    private readonly ServerConnection.GoshujinClass serverConnections = new();
    private volatile bool terminating;
    private int unauthenticatedServerConnections; // Server connections without an authenticated packet: counted by Clean(), plus those added since then.
    private int closingIncomingRelayedConnections;
    private int closingOutgoingRelayedConnections;

    #endregion

    /// <summary>
    /// Closes idle connections and releases closed connections and expired transmissions. The network unit calls this method every second.
    /// </summary>
    public void Clean()
    {
        var systemCurrentMics = Mics.GetSystem();

        ClientConnection[] clients;
        TemporaryList<ClientConnection> clientToChange = default;
        using (this.clientConnections.LockObject.EnterScope())
        {
            clients = this.clientConnections.ToArray();
        }

        foreach (var clientConnection in clients)
        {
            if (!clientConnection.IsDisposed)
            {
                if (clientConnection.IsOpeningKnockPending ||
                    GetCleanAction(clientConnection, systemCurrentMics, 0) != CleanAction.None)
                {
                    clientToChange.Add(clientConnection);
                }

                clientConnection.CleanTransmission();
            }
        }

        List<(Connection Connection, ClosedRequests Closed)>? oppositeToClose = default;
        using (this.clientConnections.LockObject.EnterScope())
        {
            foreach (var clientConnection in clientToChange)
            {// Re-evaluate under the lock: Connect() may have reused (and refreshed) the connection meanwhile.
                if (clientConnection.Goshujin != this.clientConnections)
                {
                    continue;
                }

                var action = GetCleanAction(clientConnection, systemCurrentMics, 0);
                if (action == CleanAction.Close)
                {// Open -> Closed
                    clientConnection.Logger.GetWriter(LogLevel.Debug)?.Write($"{clientConnection.ConnectionIdText} Close (unused)");
                    var closed = CloseSide(clientConnection, true);
                    if (clientConnection.OppositeConnection is { } opposite)
                    {// The peer releases both sides after the close frame, so this node closes them together, too.
                        (oppositeToClose ??= new()).Add((opposite, closed));
                    }
                }
                else if (action == CleanAction.Dispose)
                {// Closed -> Dispose
                    clientConnection.Logger.GetWriter(LogLevel.Debug)?.Write($"{clientConnection.ConnectionIdText} Disposed");
                    clientConnection.CloseAllTransmission();
                    clientConnection.ChangeStateInternal(Connection.State.Disposed);
                    clientConnection.Goshujin = null;
                }
                else
                {
                    clientConnection.SendOpeningKnock();
                }
            }
        }

        if (oppositeToClose is not null)
        {// The locks of both sides are never held together.
            foreach (var x in oppositeToClose)
            {
                this.CloseOppositeSide(x.Connection, true, x.Closed);
            }
        }

        ServerConnection[] servers;
        TemporaryList<ServerConnection> serverToChange = default;
        using (this.serverConnections.LockObject.EnterScope())
        {
            servers = this.serverConnections.ToArray();
        }

        var unauthenticated = 0;
        foreach (var serverConnection in servers)
        {
            if (!serverConnection.IsDisposed)
            {
                if (!serverConnection.Authenticated)
                {
                    unauthenticated++;
                }

                if (GetCleanAction(serverConnection, systemCurrentMics, AdditionalServerMics) != CleanAction.None)
                {
                    serverToChange.Add(serverConnection);
                }

                serverConnection.CleanTransmission();
            }
        }

        Volatile.Write(ref this.unauthenticatedServerConnections, unauthenticated); // Counted again on every pass, so that the number cannot drift.

        using (this.serverConnections.LockObject.EnterScope())
        {
            foreach (var serverConnection in serverToChange)
            {// Re-evaluate under the lock: an authenticated packet may have reopened the connection meanwhile.
                if (serverConnection.Goshujin != this.serverConnections)
                {
                    continue;
                }

                var action = GetCleanAction(serverConnection, systemCurrentMics, AdditionalServerMics);
                if (action == CleanAction.Close)
                {// Open -> Closed
                    serverConnection.Logger.GetWriter(LogLevel.Debug)?.Write($"{serverConnection.ConnectionIdText} Close (unused)");
                    CloseSide(serverConnection, true);
                }
                else if (action == CleanAction.Dispose)
                {// Closed -> Dispose
                    serverConnection.Logger.GetWriter(LogLevel.Debug)?.Write($"{serverConnection.ConnectionIdText} Disposed");
                    serverConnection.CloseAllTransmission();
                    serverConnection.ChangeStateInternal(Connection.State.Disposed);
                    serverConnection.Goshujin = null;
                }
            }
        }
    }

    /// <summary>
    /// Creates a connection for adding a relay to a circuit. Use <see cref="NetTerminal.ConnectForRelay(NetNode, bool, int, EndpointResolution)"/>.
    /// </summary>
    /// <param name="node">The relay node.</param>
    /// <param name="incomingRelay"><see langword="true"/> for the incoming circuit, or <see langword="false"/> for the outgoing circuit.</param>
    /// <param name="targetNumberOfRelays">The current number of relays in the circuit.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6.</param>
    /// <returns>The connection, or <see langword="null"/> if it could not be established.</returns>
    public async Task<ClientConnection?> ConnectForRelay(NetNode node, bool incomingRelay, int targetNumberOfRelays, EndpointResolution endpointResolution)
    {
        if (!this.NetTerminal.IsActive)
        {
            return null;
        }

        if (node.Address.RelayId != 0)
        {
            return null;
        }

        if (!this.TryCreateConnectionEndpoint(node.Address, endpointResolution, targetNumberOfRelays > 0, out var endPoint))
        {
            return null;
        }

        var circuit = incomingRelay ? this.NetTerminal.IncomingCircuit : this.NetTerminal.OutgoingCircuit;
        var relayKey = circuit.RelayKey;
        if (targetNumberOfRelays < 0 ||
            relayKey.NumberOfRelays != targetNumberOfRelays)
        {// When making a relay connection, it is necessary to specify the appropriate number of relays (the outermost layer of relays).
            return null;
        }

        // Create a new encryption key
        var seedKey = SeedKey.NewEncryption();
        var publicKey = seedKey.GetEncryptionPublicKey();

        // Create a new connection
        var packet = new ConnectPacket(publicKey, node.PublicKey.GetHashCode(), default);
        var handshakeAddress = targetNumberOfRelays > 0 ? new NetAddress(endPoint) : node.Address;
        var t = await this.packetTerminal.SendAndReceiveCore<ConnectPacket, ConnectPacketResponse>(handshakeAddress, packet, targetNumberOfRelays, default, endpointResolution, incomingRelay, true).ConfigureAwait(false); // < 0: target
        if (t.Value is null)
        {
            return default;
        }

        var newConnection = this.PrepareClientSide(node, endPoint, seedKey, node.PublicKey, packet, t.Value);
        if (newConnection is null)
        {
            return null;
        }

        newConnection.MinimumNumberOfRelays = targetNumberOfRelays;
        newConnection.IsRelayControl = true;
        newConnection.UseIncomingRelay = incomingRelay;
        if (t.RttMics != PacketTerminal.UnknownRttMics)
        {// A handshake that was sent again with the same packet id does not tell which attempt was answered. The connection then starts with the defaults, like a server connection.
            newConnection.AddRtt(t.RttMics);
        }

        using (this.clientConnections.LockObject.EnterScope())
        {// ConnectionStateCode
            if (this.terminating || this.IsClosingRelayedConnections(incomingRelay) ||
                !ReferenceEquals(relayKey, circuit.RelayKey))
            {
                return null;
            }

            newConnection.SetOpenCount(2); // Set to 2 to prevent immediate disposal.
            newConnection.Goshujin = this.clientConnections;
        }

        return newConnection;
    }

    /// <summary>
    /// Connects to a node. Use <see cref="NetTerminal.Connect(NetNode, Connection.ConnectMode, int, EndpointResolution)"/>.
    /// </summary>
    /// <param name="node">The address and public key of the node.</param>
    /// <param name="mode">Whether to reuse a connection.</param>
    /// <param name="minimumNumberOfRelays">The minimum number of relays between this node and the destination.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6.</param>
    /// <returns>The connection, or <see langword="null"/> if it could not be established.</returns>
    public async Task<ClientConnection?> Connect(NetNode node, Connection.ConnectMode mode = Connection.ConnectMode.ReuseIfAvailable, int minimumNumberOfRelays = 0, EndpointResolution endpointResolution = EndpointResolution.PreferIpv6)
    {
        if (!this.NetTerminal.IsActive)
        {
            return null;
        }

        if (NetConstants.EnableOpenSesami && node.Address.RelayId != 0)
        {// Open sesami
            var r1 = await this.packetTerminal.SendAndReceive<OpenSesamiPacket, OpenSesamiResponse>(node.Address, new()).ConfigureAwait(false);
            if (r1.Value is { } r2 && r2.SecretAddress.Validate())
            {
                node = new(r2.SecretAddress, node.PublicKey);
            }
        }

        if (minimumNumberOfRelays < this.NetTerminal.MinimumNumberOfRelays)
        {
            minimumNumberOfRelays = this.NetTerminal.MinimumNumberOfRelays;
        }

        if (!this.TryCreateConnectionEndpoint(node.Address, endpointResolution, minimumNumberOfRelays > 0, out var endPoint))
        {
            return null;
        }

        var relayKey = minimumNumberOfRelays > 0 ? this.NetTerminal.OutgoingCircuit.RelayKey : null;
        var seedKey = this.NetTerminal.NodeSeedKey;
        var publicKey = this.NetTerminal.NodePublicKey;
        if (minimumNumberOfRelays > 0)
        {
            // mode = Connection.ConnectMode.NoReuse; // Do not reuse connections.
            seedKey = SeedKey.NewEncryption(); // Do not reuse node encryption keys.
            publicKey = seedKey.GetEncryptionPublicKey();
        }

        using (this.clientConnections.LockObject.EnterScope())
        {
            if (this.terminating)
            {
                return null;
            }

            if (mode == Connection.ConnectMode.ReuseIfAvailable ||
                mode == Connection.ConnectMode.ReuseOnly)
            {// Attempts to reuse a connection that has already been connected or disconnected (but not yet disposed).
                // Several connections can have the same endpoint. Prefer one that is open.
                ClientConnection? connection = default;
                foreach (var x in this.clientConnections.DestinationEndpointChain.Enumerate(endPoint))
                {
                    if (x.IsReverse || // It belongs to a connection of the peer, and disposing it would close that connection.
                        x.IsRelayControl || // It belongs to a relay circuit, which changes its route and closes it without regard to other users.
                        x.IsUnresponsive || // The peer may have lost the connection. Without a new handshake, every request would time out as long as the application keeps trying.
                        (x.IsClosed && x.ClosedMics + NetConstants.ConnectionClosedToDisposalMics < Mics.FastSystem) || // The peer releases its side after this time. The connection can be kept longer here, for example for the reader of a stream that was received before.
                        x.MinimumNumberOfRelays < minimumNumberOfRelays ||
                        !x.DestinationNode.PublicKey.Equals(node.PublicKey))
                    {
                        continue;
                    }

                    if (x.IsOpen)
                    {
                        connection = x;
                        break;
                    }

                    connection ??= x;
                }

                if (connection is not null)
                {
                    Debug.Assert(!connection.IsDisposed);
                    connection.IncrementOpenCount();
                    if (connection.IsClosed)
                    {
                        connection.OpenAgain();
                    }
                    else
                    {
                        connection.KeepOpen();
                    }

                    return connection;
                }

                if (mode == Connection.ConnectMode.ReuseOnly)
                {
                    return default;
                }
            }
        }

        // Create a new connection
        var sourceNetNode = this.GetSourceNode(minimumNumberOfRelays);
        var packet = new ConnectPacket(publicKey, node.PublicKey.GetHashCode(), sourceNetNode);
        var handshakeAddress = minimumNumberOfRelays > 0 ? new NetAddress(endPoint) : node.Address;
        var t = await this.packetTerminal.SendAndReceiveCore<ConnectPacket, ConnectPacketResponse>(handshakeAddress, packet, minimumNumberOfRelays, default, endpointResolution, false, true).ConfigureAwait(false); // Use the same address family as endPoint; the server binds the connection to the handshake's source.
        var response = t.Value;
        if (response is null)
        {
            return default;
        }

        var ownEndpoint = response.SourceEndpoint;
        if (ownEndpoint.IsValid &&
            ownEndpoint.RelayId == 0 &&
            minimumNumberOfRelays == 0)
        {// Through relays, the server sees the relay's endpoint, which must not be recorded as this node's address.
            // The response is not authenticated: an endpoint of another address family than the handshake would make this node use a network that it does not have.
            this.netStats.ReportEndpoint(endPoint.EndPoint?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6, ownEndpoint.EndPoint);
        }

        var newConnection = this.PrepareClientSide(node, endPoint, seedKey, node.PublicKey, packet, response);
        if (newConnection is null)
        {
            return null;
        }

        newConnection.MinimumNumberOfRelays = minimumNumberOfRelays;
        if (t.RttMics != PacketTerminal.UnknownRttMics)
        {// A handshake that was sent again with the same packet id does not tell which attempt was answered. The connection then starts with the defaults, like a server connection.
            newConnection.AddRtt(t.RttMics);
        }

        using (this.clientConnections.LockObject.EnterScope())
        {// ConnectionStateCode
            if (this.terminating || (relayKey is not null &&
                (this.IsClosingRelayedConnections(false) || !ReferenceEquals(relayKey, this.NetTerminal.OutgoingCircuit.RelayKey))))
            {
                return null;
            }

            newConnection.IncrementOpenCount();
            newConnection.Goshujin = this.clientConnections;
        }

        return newConnection;
    }

    internal NetNode? GetSourceNode(int minimumNumberOfRelays)
    {// The node that a connect packet names as its sender: the address and the public key of this node, in plaintext.
        // A relayed connection hides both from the server and from the last relay, and the server could not use them: it sees another key and the address of the relay.
        return minimumNumberOfRelays == 0 && this.netStats.OwnNetNode is { } own && own.Address.IsValidIpv4AndIpv6 ? own : default;
    }

    internal void CloseRelayedConnections(bool incoming = false)
    {
        // A reverse connection is registered under the other owner's lock. Keep registration closed
        // through both snapshots and disposal without acquiring the two owner locks together.
        ref var closing = ref (incoming ? ref this.closingIncomingRelayedConnections : ref this.closingOutgoingRelayedConnections);
        Interlocked.Increment(ref closing);
        try
        {
            var connections = new List<Connection>();
            using (this.clientConnections.LockObject.EnterScope())
            {
                foreach (var connection in this.clientConnections.ToArray())
                {
                    if (connection.MinimumNumberOfRelays > 0 && connection.UseIncomingRelay == incoming)
                    {
                        connection.Goshujin = null;
                        connections.Add(connection);
                    }
                }
            }

            using (this.serverConnections.LockObject.EnterScope())
            {
                foreach (var connection in this.serverConnections.ToArray())
                {
                    if (connection.MinimumNumberOfRelays > 0 && connection.UseIncomingRelay == incoming)
                    {
                        connection.Goshujin = null;
                        connections.Add(connection);
                    }
                }
            }

            var errors = DisposeConnections(connections);
            if (errors is not null)
            {
                throw new AggregateException(errors);
            }
        }
        finally
        {
            Interlocked.Decrement(ref closing);
        }
    }

    internal ClientConnection PrepareBidirectionalConnection(ServerConnection serverConnection)
    {
        ClientConnection? orphan = null;
        using (this.clientConnections.LockObject.EnterScope())
        {
            ObjectDisposedException.ThrowIf(this.terminating, this);
            ObjectDisposedException.ThrowIf(
                serverConnection.IsClosedOrDisposed || (serverConnection.MinimumNumberOfRelays > 0 && this.IsClosingRelayedConnections(serverConnection.UseIncomingRelay)),
                serverConnection);
            if (this.clientConnections.ConnectionIdChain.TryGetValue(serverConnection.ConnectionId, out var connection) && !connection.IsDisposed)
            {
                connection.ChangeStateInternal(Connection.State.Open);
            }
            else
            {
                if (connection is not null)
                {
                    connection.Goshujin = null;
                }

                connection = new ClientConnection(serverConnection);
                connection.Goshujin = this.clientConnections;
            }

            connection.BidirectionalConnection = serverConnection;
            serverConnection.BidirectionalConnection = connection;
            if (this.terminating || serverConnection.IsClosedOrDisposed ||
                (serverConnection.MinimumNumberOfRelays > 0 && this.IsClosingRelayedConnections(serverConnection.UseIncomingRelay)) ||
                !ReferenceEquals(serverConnection.BidirectionalConnection, connection) ||
                !ReferenceEquals(connection.BidirectionalConnection, serverConnection))
            {// Close may run while the context factory is executing under the opposite owner lock.
                serverConnection.TryClearBidirectionalConnection(connection);
                if (connection.TryClearBidirectionalConnection(serverConnection))
                {
                    connection.Goshujin = null;
                    orphan = connection;
                }
            }
            else
            {
                return connection;
            }
        }

        // Dispose outside owner locks: transmission completion and context cleanup may run user code.
        var errors = orphan is null ? null : DisposeConnections([orphan]);
        throw new ObjectDisposedException(nameof(serverConnection), errors is null ? null : new AggregateException(errors));
    }

    internal ServerConnection PrepareBidirectionalConnection(ClientConnection clientConnection)
    {
        ServerConnection? orphan = null;
        using (this.serverConnections.LockObject.EnterScope())
        {
            ObjectDisposedException.ThrowIf(this.terminating, this);
            ObjectDisposedException.ThrowIf(
                clientConnection.IsClosedOrDisposed || (clientConnection.MinimumNumberOfRelays > 0 && this.IsClosingRelayedConnections(clientConnection.UseIncomingRelay)),
                clientConnection);
            if (this.serverConnections.ConnectionIdChain.TryGetValue(clientConnection.ConnectionId, out var connection) && !connection.IsDisposed)
            {// ReuseServerConnection
                // Reusing a Connection may cause inconsistencies in the enabled NetServices, but for now the current implementation does not change the NetServices.
                connection.ChangeStateInternal(Connection.State.Open);
            }
            else
            {
                if (connection is not null)
                {
                    connection.Goshujin = null;
                }

                connection = new ServerConnection(clientConnection);
                connection.Goshujin = this.serverConnections;
            }

            connection.BidirectionalConnection = clientConnection;
            clientConnection.BidirectionalConnection = connection;
            if (this.terminating || clientConnection.IsClosedOrDisposed ||
                (clientConnection.MinimumNumberOfRelays > 0 && this.IsClosingRelayedConnections(clientConnection.UseIncomingRelay)) ||
                !ReferenceEquals(clientConnection.BidirectionalConnection, connection) ||
                !ReferenceEquals(connection.BidirectionalConnection, clientConnection))
            {// Publish before rechecking: a later close captures this peer; an earlier close is rolled back here.
                clientConnection.TryClearBidirectionalConnection(connection);
                if (connection.TryClearBidirectionalConnection(clientConnection))
                {
                    connection.Goshujin = null;
                    orphan = connection;
                }
            }
            else
            {
                return connection;
            }
        }

        var errors = orphan is null ? null : DisposeConnections([orphan]);
        throw new ObjectDisposedException(nameof(clientConnection), errors is null ? null : new AggregateException(errors));
    }

    internal ClientConnection? PrepareClientSide(NetNode node, NetEndpoint endPoint, SeedKey clientSeedKey, EncryptionPublicKey serverPublicKey, ConnectPacket p, ConnectPacketResponse p2)
    {
        if (!p2.Agreement.IsValid())
        {// The server decides the agreement. Requests could not work with these values.
            this.logger.GetWriter(LogLevel.Warning)?.Write($"Invalid agreement of {node.Address}: {p2.Agreement}");
            return null;
        }

        Span<byte> material = stackalloc byte[CryptoBox.SharedSecretSize];
        if (!clientSeedKey.TryDeriveKeyMaterial(serverPublicKey, material))
        {// The node's public key cannot be used for key agreement.
            return null;
        }

        // CreateEmbryo: Blake2B(Client salt(8), Server salt(8), Key material(32), Client public(32), Server public(32))
        var embryo = new byte[Connection.EmbryoSize];
        Span<byte> buffer = stackalloc byte[8 + 8 + CryptoBox.SharedSecretSize + CryptoBox.PublicKeySize + CryptoBox.PublicKeySize]; // Client salt(8), Server salt(8), Key material(32), Client public(32), Server public(32)
        var span = buffer;
        BitConverter.TryWriteBytes(span, p.ClientSalt);
        span = span.Slice(sizeof(ulong));
        BitConverter.TryWriteBytes(span, p2.ServerSalt);
        span = span.Slice(sizeof(ulong));
        material.CopyTo(span);
        span = span.Slice(CryptoBox.SharedSecretSize);
        clientSeedKey.GetEncryptionPublicKeySpan().CopyTo(span);
        span = span.Slice(CryptoBox.PublicKeySize);
        serverPublicKey.AsSpan().CopyTo(span);
        Blake2B.Get512Span(buffer, embryo);

        var connectionId = BitConverter.ToUInt64(embryo.AsSpan(0));
        var connection = new ClientConnection(this.NetTerminal.PacketTerminal, this, connectionId, node, endPoint);
        connection.Initialize(p2.Agreement, embryo);

        return connection;
    }

    internal bool PrepareServerSide(NetEndpoint endPoint, ConnectPacket p, ConnectPacketResponse p2, int relayNumber, RelayKey? expectedRelayKey = null, bool incomingRelay = true)
    {
        var circuit = incomingRelay ? this.NetTerminal.IncomingCircuit : this.NetTerminal.OutgoingCircuit;
        if (relayNumber > 0)
        {
            expectedRelayKey ??= circuit.RelayKey;
        }

        if (Volatile.Read(ref this.unauthenticatedServerConnections) >= this.MaxUnauthenticatedServerConnections)
        {// Anyone can send a connect packet, even with a forged address, and each of them creates a connection that is kept for a while.
            return false;
        }

        var node = new NetNode(in endPoint, p.ClientPublicKey);
        Span<byte> material = stackalloc byte[CryptoBox.SharedSecretSize];
        if (!this.NetTerminal.NodeSeedKey.TryDeriveKeyMaterial(p.ClientPublicKey, material))
        {// The client's public key cannot be used for key agreement.
            return false;
        }

        // CreateEmbryo: Blake2B(Client salt(8), Server salt(8), Key material(32), Client public(32), Server public(32))
        var embryo = new byte[Connection.EmbryoSize];
        Span<byte> buffer = stackalloc byte[8 + 8 + CryptoBox.SharedSecretSize + CryptoBox.PublicKeySize + CryptoBox.PublicKeySize];
        var span = buffer;
        BitConverter.TryWriteBytes(span, p.ClientSalt);
        span = span.Slice(sizeof(ulong));
        BitConverter.TryWriteBytes(span, p2.ServerSalt);
        span = span.Slice(sizeof(ulong));
        material.CopyTo(span);
        span = span.Slice(CryptoBox.SharedSecretSize);
        p.ClientPublicKey.AsSpan().CopyTo(span);
        span = span.Slice(CryptoBox.PublicKeySize);
        this.NetTerminal.NodeSeedKey.GetEncryptionPublicKeySpan().CopyTo(span);
        Blake2B.Get512Span(buffer, embryo);

        var connectionId = BitConverter.ToUInt64(embryo.AsSpan(0));
        var connection = new ServerConnection(this.NetTerminal.PacketTerminal, this, connectionId, node, endPoint);
        connection.Initialize(p2.Agreement, embryo);
        connection.MinimumNumberOfRelays = relayNumber;
        if (relayNumber > 0)
        {
            connection.UseIncomingRelay = incomingRelay;
        }

        if (relayNumber == 0 &&
            !this.netStats.NodeControl.HasSufficientActiveNodes &&
            p.SourceNode is { } sourceNode &&
            sourceNode.PublicKey.Equals(p.ClientPublicKey) &&
            sourceNode.Address.Equals(endPoint.EndPoint))
        {// The source node is unauthenticated plaintext; accept it only when it describes the sender's own key and address.
            // It is not recorded yet: the sender has not shown that it holds the key, and the address of a datagram can be forged. The first authenticated packet of the connection confirms it.
            connection.SourceNode = sourceNode;
        }

        bool accepted;
        using (this.serverConnections.LockObject.EnterScope())
        {// ConnectionStateCode
            accepted = !this.terminating && (relayNumber <= 0 ||
                (!this.IsClosingRelayedConnections(incomingRelay) &&
                expectedRelayKey!.NumberOfRelays >= relayNumber &&
                ReferenceEquals(expectedRelayKey, circuit.RelayKey)));
            if (accepted)
            {
                connection.Goshujin = this.serverConnections;
                Interlocked.Increment(ref this.unauthenticatedServerConnections);
            }
        }

        if (!accepted)
        {// A deferred handshake or context factory may have outlived its circuit. Dispose user state outside the owner lock.
            var errors = DisposeConnections([connection]);
            if (errors is not null)
            {
                throw new AggregateException(errors);
            }

            return false;
        }

        /*if (this.netStats.NodeControl.RestorationNode is null)
        {
            this.netStats.NodeControl.RestorationNode = node;
        }*/

        return true;
    }

    /// <summary>
    /// Closes a connection, and with it the opposite side of a bidirectional connection.
    /// </summary>
    /// <param name="connection">One side of the connection.</param>
    /// <param name="sendCloseFrame">Whether to tell the peer.</param>
    /// <param name="releaseReference">Whether to release a reference of a client connection. The connection is closed if it was the last one.</param>
    /// <param name="closedByPeer">The requests that a close frame of the peer has named. The default value if there is no frame, or if it names none.</param>
    internal void CloseInternal(Connection connection, bool sendCloseFrame, bool releaseReference = false, ClosedRequests closedByPeer = default)
    {
        if (GetOwnerLock(connection) is not { } lockObject)
        {
            connection.CloseTransmissions();
            return;
        }

        Connection? opposite;
        ClosedRequests closed;
        using (lockObject.EnterScope())
        {
            if (releaseReference && connection is ClientConnection clientConnection)
            {
                if (clientConnection.DecrementOpenCount() > 0)
                {
                    return;
                }

                // Clamp a count made negative by redundant Dispose calls. A forced close keeps the count: holders still own their
                // references, and resetting it would let a stale Dispose close the connection after Connect() has reused it.
                clientConnection.SetOpenCount(0);
            }

            if (closedByPeer != default && connection.IsOpenedAgainSince(closedByPeer))
            {
                return;
            }

            closed = CloseSide(connection, sendCloseFrame);
            opposite = connection.OppositeConnection; // Both sides stay linked, because they always belong together: the next requests can open one of them or both again.
        }

        if (opposite is not null)
        {// The locks of both sides are never held together.
            this.CloseOppositeSide(opposite, sendCloseFrame, closed);
        }
    }

    /// <summary>
    /// Closes the opposite side of a connection that has just been closed, unless the connection was opened again in the meantime.
    /// </summary>
    /// <param name="connection">The opposite side.</param>
    /// <param name="sendCloseFrame">Whether to tell the peer.</param>
    /// <param name="closed">The requests of both sides that have ended with the closing.</param>
    internal void CloseOppositeSide(Connection connection, bool sendCloseFrame, ClosedRequests closed)
    {
        if (GetOwnerLock(connection) is not { } lockObject)
        {
            connection.CloseTransmissions();
            return;
        }

        using (lockObject.EnterScope())
        {
            if (connection.OppositeConnection is { IsOpen: true })
            {// The connection was opened again, and this side belongs to it. Only the earlier requests end.
                connection.CloseEarlierTransmissions(closed.GetLastId(connection));
                return;
            }

            CloseSide(connection, sendCloseFrame, closed);
        }
    }

    internal void ProcessSend(NetSender netSender)
    {
        // CongestionControl
        lock (this.CongestionControlList)
        {
            var currentMics = Mics.FastSystem;
            var elapsedMics = this.lastCongestionControlMics == 0 ? 0 : currentMics - this.lastCongestionControlMics;
            this.lastCongestionControlMics = currentMics;
            var elapsedMilliseconds = elapsedMics * 0.001d;

            var congestionControlNode = this.CongestionControlList.First;
            while (congestionControlNode is not null)
            {
                var nextNode = congestionControlNode.Next; // Remove() detaches the node, so read the successor first.
                if (!congestionControlNode.Value.Process(netSender, elapsedMics, elapsedMilliseconds))
                {
                    this.CongestionControlList.Remove(congestionControlNode);
                }

                congestionControlNode = nextNode;
            }
        }

        using (this.LockSend.EnterScope())
        {
            // CongestedList: Move to SendList when congestion is resolved.
            var currentNode = this.CongestedList.Last; // To maintain order in SendList, process from the last node.
            while (currentNode is not null)
            {
                var previousNode = currentNode.Previous;

                var connection = currentNode.Value;
                if (connection.IsClosedOrDisposed || // Its congestion control is not processed anymore.
                    connection.CongestionControl is null ||
                    !connection.CongestionControl.IsCongested)
                {// No congestion control or not congested
                    this.CongestedList.Remove(currentNode);
                    this.SendList.AddFirst(currentNode);
                }

                currentNode = previousNode;
            }

            // SendList: For fairness, send packets one at a time
            while (this.SendList.First is { } node)
            {
                if (!netSender.CanSend)
                {
                    return;
                }

                var connection = node.Value;
                var result = connection.ProcessSingleSend(netSender);
                if (result == ProcessSendResult.Complete)
                {// Delete the node if there is no transmission to send.
                    this.SendList.Remove(node);
                }
                else if (result == ProcessSendResult.Remaining)
                {// If there are remaining packets, move it to the end.
                    this.SendList.MoveToLast(node);
                }
                else
                {// If in a congested state, move it to the CongestedList.
                    this.SendList.Remove(node);
                    this.CongestedList.AddFirst(node);
                }
            }
        }
    }

    internal void ProcessReceive(NetEndpoint endpoint, bool outgoingRelay, ushort packetUInt16, BytePool.RentedMemory toBeShared)
    {// Checked: toBeShared.Length
        // PacketHeaderCode
        var connectionId = BitConverter.ToUInt64(toBeShared.Span.Slice(RelayHeader.RelayIdLength + 6)); // ConnectionId
        if (NetConstants.LogLowLevelNet)
        {
            // this.logger.GetWriter(LogLevel.Debug)?.Write($"{(ushort)connectionId:x4} Receive actual");
        }

        if (packetUInt16 < 384)
        {// Client -> Server
            ServerConnection? connection = default;
            using (this.serverConnections.LockObject.EnterScope())
            {
                this.serverConnections.ConnectionIdChain.TryGetValue(connectionId, out connection);
            }

            if (connection is not null &&
                (!outgoingRelay || !connection.UseIncomingRelay) &&
                connection.DestinationEndpoint.Equals(endpoint))
            {// Outgoing circuits can carry requests for an existing bidirectional connection.
             // A closed connection is reopened by Connection.ProcessReceive() only after authentication.
                connection.ProcessReceive(toBeShared);
            }
        }
        else
        {// Server -> Client (Response)
            ClientConnection? connection = default;
            using (this.clientConnections.LockObject.EnterScope())
            {
                this.clientConnections.ConnectionIdChain.TryGetValue(connectionId, out connection);
            }

            if (connection is not null &&
                connection.DestinationEndpoint.Equals(endpoint))
            {
                connection.ProcessReceive(toBeShared);
            }
        }
    }

    internal void ReopenServerConnection(ServerConnection connection)
    {// Reopen (Closed -> Open), ReuseServerConnection. Called after a received packet has been authenticated.
        using (this.serverConnections.LockObject.EnterScope())
        {
            if (!this.terminating && connection.Goshujin == this.serverConnections &&
                connection.CurrentState == Connection.State.Closed)
            {// Reusing a Connection may cause inconsistencies in the enabled NetServices, but for now the current implementation does not change the NetServices.
                connection.ChangeStateInternal(Connection.State.Open);
            }
        }
    }

    internal void SetReceiveTransmissionGapForTest(uint gap)
    {
        this.ReceiveTransmissionGap = gap;
    }

    internal Task Terminate(CancellationToken cancellationToken)
    {
        this.terminating = true;
        ClientConnection[] clients;
        using (this.clientConnections.LockObject.EnterScope())
        {
            clients = this.clientConnections.ToArray();
            this.clientConnections.ClearAll();
        }

        ServerConnection[] servers;
        using (this.serverConnections.LockObject.EnterScope())
        {
            servers = this.serverConnections.ToArray();
            this.serverConnections.ClearAll();
        }

        // Shutdown must release all leases even when cancellation or a user callback fails.
        // Invoke callbacks after detaching connections and releasing the owner locks.
        var errors = DisposeConnections(clients.Concat<Connection>(servers));
        return errors is null ? Task.CompletedTask : Task.FromException(new AggregateException(errors));
    }

    private static ClosedRequests CloseSide(Connection connection, bool sendCloseFrame)
    {// lock (this.clientConnections.SyncObject) or lock (this.serverConnections.SyncObject)
        // The opposite side is closed already, or right after this one. So the close frame names its requests, too.
        return CloseSide(connection, sendCloseFrame, connection.OppositeConnection is { } opposite ? default(ClosedRequests).Add(opposite) : default);
    }

    private static ClosedRequests CloseSide(Connection connection, bool sendCloseFrame, ClosedRequests closed)
    {// lock (this.clientConnections.SyncObject) or lock (this.serverConnections.SyncObject). closed: the requests of the opposite side.
        var isOpen = connection.IsOpen;
        if (isOpen)
        {// Open -> Close
            connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{connection.ConnectionIdText} Open -> Closed, SendCloseFrame {sendCloseFrame}");
            connection.ChangeStateInternal(Connection.State.Closed);
            Interlocked.MemoryBarrier(); // The callers read the opposite side after the change of the state: see PrepareBidirectionalConnection().
        }

        closed = closed.Add(connection); // After the change of the state: no further request is created.
        if (isOpen && sendCloseFrame)
        {
            connection.SendCloseFrame(closed);
        }

        connection.CloseTransmissions();
        return closed;
    }

    private static SemaphoreLock? GetOwnerLock(Connection connection)
        => connection is ClientConnection client ? client.Goshujin?.LockObject : (connection as ServerConnection)?.Goshujin?.LockObject;

    private static List<Exception>? DisposeConnections(IEnumerable<Connection> connections)
    {
        List<Exception>? errors = null;
        foreach (var connection in connections)
        {
            try
            {
                try
                {
                    if (connection.IsOpen)
                    {
                        connection.ChangeStateInternal(Connection.State.Closed);
                    }
                }
                finally
                {
                    connection.ChangeStateInternal(Connection.State.Disposed);
                }
            }
            catch (Exception exception)
            {
                (errors ??= new()).Add(exception);
            }

            try
            {
                connection.CloseAllTransmission();
            }
            catch (Exception exception)
            {
                (errors ??= new()).Add(exception);
            }
        }

        return errors;
    }

    private enum CleanAction
    {
        None,
        Close,
        Dispose,
    }

    private static CleanAction GetCleanAction(Connection connection, long systemCurrentMics, long additionalDisposalMics)
    {
        if (connection.IsOpen)
        {
            if (connection.IsServer && connection.OppositeConnection is { IsOpen: true })
            {// Both sides of a bidirectional connection are closed together, because every packet keeps both of them open. The client side decides.
                return CleanAction.None;
            }

            var retentionMics = connection.Agreement.MinimumConnectionRetentionMics;
            if (connection.MayHaveRequestInProgress)
            {// No packet is exchanged while a request handler runs. Closing the connection would fail the request before its own timeout.
                retentionMics = Math.Max(retentionMics, connection.MaxIdleTransmissionMics);
            }

            var idleMics = systemCurrentMics - connection.LastEventMics;
            if (connection.IsServer != connection.IsOppositeSide)
            {// This node has accepted the connection. The node that has connected closes an idle connection first: the close frame of this node could cross a request,
                // which would be executed here, although the caller gets Closed and sends it again on the next connection.
                idleMics -= NetConstants.AcceptedConnectionMarginMics;
            }

            if (idleMics > retentionMics)
            {// Not a sum, because a very long retention would overflow and close the connection at once.
                return CleanAction.Close;
            }
            else if (connection.IsClient && connection.IsForgottenByPeer)
            {// Requests keep the connection open, but the peer cannot answer them anymore. Closed tells the application to connect again.
                return CleanAction.Close;
            }
        }
        else if (connection.IsClosed)
        {
            if (connection.OppositeConnection is not { IsOpen: true } && // Otherwise the peer can still use this direction, and its next request opens this side.
                connection.LastEventMics + NetConstants.ConnectionClosedToDisposalMics + additionalDisposalMics < systemCurrentMics &&
                !connection.HasReadableStream(systemCurrentMics))
            {// Disposal ends every stream, so it waits for a reader that still consumes the data of a stream that was received before the connection was closed.
                return CleanAction.Dispose;
            }
        }

        return CleanAction.None;
    }

    private bool IsClosingRelayedConnections(bool incoming)
        => incoming ? Volatile.Read(ref this.closingIncomingRelayedConnections) > 0 : Volatile.Read(ref this.closingOutgoingRelayedConnections) > 0;

    private bool TryCreateConnectionEndpoint(NetAddress address, EndpointResolution endpointResolution, bool relayed, out NetEndpoint endpoint)
    {
        if (!relayed)
        {
            return this.netStats.TryCreateEndpoint(ref address, endpointResolution, out endpoint);
        }

        // A relay must contact the advertised address, even when a direct connection would use our loopback alias.
        endpoint = default;
        if (endpointResolution is EndpointResolution.PreferIpv6 or EndpointResolution.NetAddress)
        {
            if ((this.netStats.IsIpv6Supported || !address.IsValidIpv4) && address.TryCreateIpv6(ref endpoint))
            {
                return true;
            }

            return address.TryCreateIpv4(ref endpoint);
        }

        return endpointResolution switch
        {
            EndpointResolution.Ipv4 => address.TryCreateIpv4(ref endpoint),
            EndpointResolution.Ipv6 => address.TryCreateIpv6(ref endpoint),
            _ => false,
        };
    }
}
