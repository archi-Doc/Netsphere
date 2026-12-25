// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Netsphere.Relay;

/// <summary>
/// Represents a chain of relays between this node and other nodes, which hides the address of this node from them.
/// </summary>
public class RelayCircuit
{
    private const int MaxOutgoingSerialRelays = 5;
    private const int MaxIncomingSerialRelays = 1;
    private static readonly long PingIntervalMics = Mics.FromSeconds(60);

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayCircuit"/> class. Use <see cref="NetTerminal.IncomingCircuit"/> or <see cref="NetTerminal.OutgoingCircuit"/> instead of creating an instance.
    /// </summary>
    /// <param name="netTerminal">The owner.</param>
    /// <param name="incoming"><see langword="true"/> for an incoming circuit.</param>
    public RelayCircuit(NetTerminal netTerminal, bool incoming)
    {
        this.netTerminal = netTerminal;
        this.IsIncoming = incoming;

        this.logger = this.netTerminal.LogUnit.RootLogService.GetLogger<RelayCircuit>();
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets or sets a value indicating whether other nodes may ask for the direct address of this node. The feature is currently disabled in the library.
    /// </summary>
    public bool AllowOpenSesami { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether nodes to which this node has not connected can reach it through the relay. Set it to <see langword="true"/> before <see cref="NewAssignRelayBlock()"/> to accept connections through an incoming circuit.
    /// </summary>
    public bool AllowUnknownIncoming { get; set; }

    /// <summary>
    /// Gets the number of relays in the circuit.
    /// </summary>
    public int NumberOfRelays
        => this.relayKey.NumberOfRelays;

    /// <summary>
    /// Gets a value indicating whether other nodes use this circuit to reach this node. Otherwise this node uses it to connect to others.
    /// </summary>
    public bool IsIncoming { get; }

    /// <summary>
    /// Gets the kind of the circuit as text, for logs.
    /// </summary>
    public string KindText => this.IsIncoming switch
    {
        true => "Incoming",
        false => "Outgoing",
    };

    internal RelayKey RelayKey
        => this.relayKey;

    private readonly NetTerminal netTerminal;
    private readonly ILogger logger;
    private readonly RelayNode.GoshujinClass relayNodes = new();
    private readonly SemaphoreSlim mutationLock = new(1, 1);
    private readonly RelaySalt salt = new(); // One counter for all keys of the circuit: a relay keeps its keys when another relay is added.

    private volatile RelayKey relayKey = new();
    private long lastPingMics;
    private long lastKeepAliveMics; // using (this.relayNodes.LockObject.EnterScope())

    #endregion

    /// <summary>
    /// Creates a request for a relay with new key material. Sign it as <see cref="Netsphere.Crypto.CertificateToken{T}"/>, send it to the relay node, and pass the response to <see cref="AddRelay"/>.
    /// </summary>
    /// <returns>The request.</returns>
    public AssignRelayBlock NewAssignRelayBlock()
        => new(this.AllowOpenSesami, this.AllowUnknownIncoming);

    /// <summary>
    /// Gets the address of the outermost relay, including the relay id. For an incoming circuit, other nodes connect to this address with the public key of this node.
    /// </summary>
    /// <param name="netAddress">The address.</param>
    /// <returns><see langword="false"/> if the circuit has no relay.</returns>
    public bool TryGetOutermostAddress([MaybeNullWhen(false)] out NetAddress netAddress)
    {
        using (this.relayNodes.LockObject.EnterScope())
        {
            if (this.relayNodes.LinkedListChain.Last is { } last)
            {
                netAddress = new(last.OuterRelayId, last.Address);
                return true;
            }
            else
            {
                netAddress = default;
                return false;
            }
        }
    }

    /// <summary>
    /// Adds a relay to the end of the circuit.
    /// </summary>
    /// <param name="assignRelayBlock">The request created by <see cref="NewAssignRelayBlock()"/>.</param>
    /// <param name="assignRelayResponse">The response of the relay node.</param>
    /// <param name="clientConnection">The connection to the relay node, created by <see cref="NetTerminal.ConnectForRelay"/>. The circuit holds its own reference, so the caller disposes the connection once after this method. The circuit is closed if the connection is closed.</param>
    /// <returns>The result. The whole circuit is closed if the previous relay could not be extended.</returns>
    /// <remarks>An outgoing circuit can have up to five relays, and an incoming circuit one relay.<br/>
    /// When a relay is added to a circuit that already has relays, the connections that use the circuit are closed:
    /// their servers know them by the address of the relay that was the last one, and this relay forwards only to the new relay from now on. Connect again after the circuit is complete.</remarks>
    public async Task<RelayResult> AddRelay(AssignRelayBlock assignRelayBlock, AssignRelayResponse assignRelayResponse, ClientConnection clientConnection)
    {
        if (assignRelayResponse.Result != RelayResult.Success)
        {
            return assignRelayResponse.Result;
        }

        if (assignRelayResponse.InnerRelayId == 0 || assignRelayResponse.OuterRelayId == 0 ||
            assignRelayResponse.InnerRelayId == assignRelayResponse.OuterRelayId ||
            assignRelayBlock.InnerKeyAndNonce is not { Length: AssignRelayBlock.KeyAndNonceSize })
        {
            return RelayResult.InvalidEndpoint;
        }

        if (clientConnection.DestinationEndpoint.RelayId != 0)
        {
            return RelayResult.InvalidEndpoint;
        }

        if (assignRelayResponse.RelayNetAddress.IsValid &&
            !assignRelayResponse.RelayNetAddress.Equals(clientConnection.DestinationEndpoint.EndPoint))
        {
            return RelayResult.InvalidEndpoint;
        }

        await this.mutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var relayId = assignRelayResponse.InnerRelayId;
            ClientConnection? lastConnection;
            using (this.relayNodes.LockObject.EnterScope())
            {
                var result = this.CanAddRelayInternal(relayId, clientConnection.DestinationEndpoint);
                if (result != RelayResult.Success)
                {
                    return result;
                }

                if (!clientConnection.IsOpen || clientConnection.MinimumNumberOfRelays != this.relayNodes.Count)
                {
                    return RelayResult.ConnectionFailure;
                }

                lastConnection = this.relayNodes.LinkedListChain.Last?.ClientConnection;
            }

            var node = new RelayNode(assignRelayBlock, assignRelayResponse, clientConnection);
            if (lastConnection is not null)
            {
                var outerEndpoint = new NetEndpoint(relayId, clientConnection.DestinationEndpoint.EndPoint);
                var block = new SetupRelayBlock(outerEndpoint, node.InnerKeyAndNonce);
                var response = await lastConnection.SendAndReceive<SetupRelayBlock, SetupRelayResponse>(block, SetupRelayBlock.DataId).ConfigureAwait(false);
                if (response.Result != NetResult.Success || response.Value is null)
                {
                    // A lost response may hide a successful remote setup. The old last hop can no longer be used as an exit.
                    await this.CloseCore().ConfigureAwait(false);
                    return RelayResult.ConnectionFailure;
                }

                if (response.Value.Result != RelayResult.Success)
                {
                    return response.Value.Result;
                }
            }

            var connectionFailure = false;
            using (this.relayNodes.LockObject.EnterScope())
            {
                if (!clientConnection.IsOpen || lastConnection is { IsOpen: false })
                {
                    connectionFailure = true;
                }
                else
                {
                    clientConnection.UseIncomingRelay = this.IsIncoming;
                    clientConnection.MinimumNumberOfRelays = -this.relayNodes.Count - 1; // Configure it as a relay connection and specify the relay circuit number to send data through the relay (use NetAddress.Relay).
                    clientConnection.Agreement.MinimumConnectionRetentionMics = assignRelayResponse.RetensionMics;
                    this.relayNodes.Add(node);
                    this.ResetRelayKeyInternal();
                }
            }

            if (connectionFailure)
            {
                await this.CloseCore().ConfigureAwait(false);
                return RelayResult.ConnectionFailure;
            }

            if (lastConnection is not null)
            {// The exit of the circuit has moved. Servers bound the existing connections to the old exit, which is an inner relay now.
             // Their packets would leave through the new exit and be dropped, and nothing would tell the application before the timeouts.
             // The new key is published, so a handshake that began with the old one is rejected and no connection escapes.
                this.netTerminal.ConnectionTerminal.CloseRelayedConnections(this.IsIncoming);
            }

            return RelayResult.Success;
        }
        finally
        {
            this.mutationLock.Release();
        }
    }

    /// <summary>
    /// Removes a circuit containing a closed relay, publishing new keys only when the circuit changes.
    /// </summary>
    public void Clean()
    {
        if (!this.mutationLock.Wait(0))
        {
            return;
        }

        try
        {
            using (this.relayNodes.LockObject.EnterScope())
            {
                var broken = false;
                var x = this.relayNodes.LinkedListChain.First;
                while (x is not null)
                {
                    if (!x.ClientConnection.IsOpen)
                    {
                        broken = true;
                        break;
                    }

                    x = x.LinkedListLink.Next;
                }

                if (!broken)
                {
                    this.KeepAliveInternal();
                    return;
                }

                // The healthy prefix still points to the removed outer hop on its relay servers.
                // Without a protocol operation to clear those endpoints, publishing that prefix would leave a broken circuit.
                while (this.relayNodes.LinkedListChain.Last is { } node)
                {
                    if (NetConstants.LogRelay)
                    {
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Removed (Clean) {node.ToString()}");
                    }

                    node.Remove();
                }

                this.ResetRelayKeyInternal();
            }

            this.netTerminal.ConnectionTerminal.CloseRelayedConnections(this.IsIncoming);
        }
        finally
        {
            this.mutationLock.Release();
        }
    }

    /// <summary>
    /// Keeps an incoming circuit open by sending a ping every 60 seconds. The library calls this method periodically.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the ping was answered or timed out.</returns>
    public async Task Maintain(CancellationToken cancellationToken)
    {
        if (this.NumberOfRelays > 0 && this.IsIncoming)
        {// Ping
            if (this.lastPingMics + PingIntervalMics < Mics.FastSystem)
            {
                this.lastPingMics = Mics.FastSystem;
                var relayKey = this.relayKey;
                var r = await this.netTerminal.PacketTerminal.SendAndReceive<PingRelayPacket, PingRelayResponse>(NetAddress.Relay, new(), this.NumberOfRelays, cancellationToken, EndpointResolution.PreferIpv6, this.IsIncoming);
                // Console.WriteLine(r.Result);
                if (r.Result == NetResult.Success)
                {// The first relay answers its owner without the relay envelope, so this response does not pass through RelayKey.TryDecrypt().
                    relayKey.SetReceived();
                }
            }
        }
    }

    /// <summary>
    /// Closes the circuit and all connections that use it.
    /// </summary>
    /// <returns>A task that completes when the circuit is closed.</returns>
    public async Task Close()
    {
        await this.mutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.CloseCore().ConfigureAwait(false);
        }
        finally
        {
            this.mutationLock.Release();
        }
    }

    /// <summary>
    /// Determines whether a relay can be added to the circuit.
    /// </summary>
    /// <param name="relayId">The inner relay id of the relay.</param>
    /// <param name="endpoint">The endpoint of the relay node.</param>
    /// <returns><see cref="RelayResult.Success"/>, or the reason why the relay cannot be added.</returns>
    public RelayResult CanAddRelay(RelayId relayId, NetEndpoint endpoint)
    {
        using (this.relayNodes.LockObject.EnterScope())
        {
            return this.CanAddRelayInternal(relayId, endpoint);
        }
    }

    /// <summary>
    /// Gets a description of the circuit for diagnostics. It contains the addresses of the relays.
    /// </summary>
    /// <returns>The description.</returns>
    public string UnsafeToString()
    {
        var sb = new StringBuilder();
        using (this.relayNodes.LockObject.EnterScope())
        {
            var i = 0;
            foreach (var x in this.relayNodes)
            {
                sb.Append($"{i++}: {x.ToString()}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Asks all relays for their state and gets a description for diagnostics. It contains the addresses of the relays.
    /// </summary>
    /// <returns>The description. Relays that did not answer are omitted.</returns>
    public async Task<string> UnsafeDetailedToString()
    {
        NetEndpoint[] endpointArray;
        using (this.relayNodes.LockObject.EnterScope())
        {
            endpointArray = this.relayNodes.Select(x => x.Endpoint).ToArray();
        }

        var responses = new PingRelayResponse?[endpointArray.Length];
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(NetConstants.DefaultPacketTransmissionTimeout);
        var task = Parallel.ForAsync(0, endpointArray.Length, cts.Token, async (i, cancellationToken) =>
        {
            var relayNumber = -(1 + i); // this.incoming ? 0 : -(1 + i);
            var rr = await this.netTerminal.PacketTerminal.SendAndReceive<PingRelayPacket, PingRelayResponse>(NetAddress.Relay, new(), relayNumber, cancellationToken, EndpointResolution.PreferIpv6, this.IsIncoming);
            if (rr.Result == NetResult.Success &&
            rr.Value is { } response)
            {
                responses[i] = response;
            }
        });

        try
        {
            await task;
        }
        catch
        {
        }

        var sb = new StringBuilder();
        for (var i = 0; i < endpointArray.Length; i++)
        {
            if (responses[i] is { } response)
            {
                sb.AppendLine($"{i}: {endpointArray[i].ToString()} {response.ToString()}");
            }
        }

        return sb.ToString();
    }

    /*internal bool TryEncrypt(int relayNumber, NetAddress destination, ReadOnlySpan<byte> content, out BytePool.RentedMemory encrypted, out NetEndpoint relayEndpoint)
        => this.relayKey.TryEncrypt(relayNumber, destination, content, out encrypted, out relayEndpoint);*/

    private async Task CloseCore()
    {
        while (true)
        {
            using (this.relayNodes.LockObject.EnterScope())
            {// Close sequentially starting from the outermost node.
                RelayNode? node = this.relayNodes.LinkedListChain.Last;
                if (node is null)
                {
                    break;
                }

                node.Remove();
                if (this.relayNodes.Count == 0)
                {
                    break;
                }
            }

            // Send packets with a time delay.
            await Task.Delay(10);
        }

        using (this.relayNodes.LockObject.EnterScope())
        {
            this.relayNodes.ClearAll();
            this.ResetRelayKeyInternal();
        }

        this.netTerminal.ConnectionTerminal.CloseRelayedConnections(this.IsIncoming);
    }

    private void ResetRelayKeyInternal()
    {// using (this.relayNodes.LockObject.EnterScope())
        this.relayKey = new(this.relayNodes, this.salt);
    }

    private void KeepAliveInternal()
    {// using (this.relayNodes.LockObject.EnterScope())
        // The control connections carry no packets of their own while the circuit is in use, and must not be closed as unused.
        // Only received packets count: sending does not show that the relays are still there, so a dead circuit expires.
        var receivedMics = this.relayKey.LastReceivedMics;
        if (receivedMics <= this.lastKeepAliveMics)
        {
            return;
        }

        this.lastKeepAliveMics = receivedMics;
        var x = this.relayNodes.LinkedListChain.First;
        while (x is not null)
        {
            x.ClientConnection.UpdateLastEventMics();
            x = x.LinkedListLink.Next;
        }
    }

    private RelayResult CanAddRelayInternal(RelayId relayId, NetEndpoint endpoint)
    {// using (this.relayNodes.LockObject.EnterScope())
        if (endpoint.RelayId != 0)
        {
            return RelayResult.InvalidEndpoint;
        }

        if (this.IsIncoming)
        {// Incoming circuit
            if (this.relayNodes.Count >= MaxIncomingSerialRelays)
            {
                return RelayResult.SerialRelayLimit;
            }
        }
        else
        {// Outgoing circuit
            if (this.relayNodes.Count >= MaxOutgoingSerialRelays)
            {
                return RelayResult.SerialRelayLimit;
            }
        }

        if (this.relayNodes.RelayIdChain.ContainsKey(relayId))
        {
            return RelayResult.DuplicateRelayId;
        }

        return RelayResult.Success;
    }
}
